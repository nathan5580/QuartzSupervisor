using QuartzSupervisor.Bridge;

namespace QuartzSupervisor.Integration;

/// <summary>One short-lived snapshot per circuit and target. A command invalidates it immediately.</summary>
internal sealed class Quartz3Client(RemoteDirectory directory, QuartzApi api, SchedulerSummary target, SchedulerDashboardOptions options, ISchedulerDashboardUpdates updates)
{
    private readonly string _path = $"schedulers/{Uri.EscapeDataString(target.NativeName)}/";
    private readonly SemaphoreSlim _read = new(1, 1);
    private Quartz3View? view;
    private DateTimeOffset expires;
    private DateTimeOffset? observed;

    internal async Task<Quartz3View> ReadAsync(CancellationToken ct)
    {
        await _read.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var changed = updates.GetFreshness(target.Name).LastUpdatedUtc;
            if (view is not null && expires > DateTimeOffset.UtcNow && changed == observed) return view;
            using var client = directory.Client(api);
            var snapshot = await client.GetFromJsonAsync<BridgeSnapshot>(_path + "snapshot", ct).ConfigureAwait(false);
            if (snapshot?.Name != target.NativeName) throw new HttpRequestException("Unexpected scheduler identity.");
            observed = changed;
            expires = DateTimeOffset.UtcNow.AddSeconds(1);
            return view = new Quartz3View(target.Name, snapshot, options.PageSize);
        }
        finally { _read.Release(); }
    }

    internal async Task<bool> SendAsync(BridgeCommand command, CancellationToken ct)
    {
        using var client = directory.Client(api);
        using var response = await client.PostAsJsonAsync(_path + "commands", command, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await _read.WaitAsync(ct).ConfigureAwait(false);
        try { view = null; }
        finally { _read.Release(); }
        return await response.Content.ReadFromJsonAsync<bool>(ct).ConfigureAwait(false);
    }

    private async Task<BridgeForecast> ForecastAsync(DateTimeOffset from, DateTimeOffset to, int take,
        string? group, string? name, string? search, CancellationToken ct)
    {
        var query = $"forecast?from={Uri.EscapeDataString(from.ToString("O"))}&to={Uri.EscapeDataString(to.ToString("O"))}&take={take}";
        if (group is not null && name is not null) query += "&group=" + Uri.EscapeDataString(group) + "&name=" + Uri.EscapeDataString(name);
        if (!string.IsNullOrWhiteSpace(search)) query += "&search=" + Uri.EscapeDataString(search);
        using var client = directory.Client(api);
        return await client.GetFromJsonAsync<BridgeForecast>(_path + query, ct).ConfigureAwait(false)
            ?? throw new HttpRequestException("No forecast returned by this scheduler.");
    }

    internal async Task<TriggerDetails?> TriggerAsync(string group, string name, CancellationToken ct)
    {
        var data = await ReadAsync(ct).ConfigureAwait(false);
        var trigger = data.Trigger(group, name);
        if (trigger is null) return null;
        var now = DateTimeOffset.UtcNow;
        var forecast = await ForecastAsync(now, now.AddYears(5), 10, group, name, null, ct).ConfigureAwait(false);
        return trigger with { NextFireTimes = forecast.Items.Select(f => f.Time).ToArray() };
    }

    internal async Task<DashboardTimeline> TimelineAsync(DateTimeOffset from, DateTimeOffset to, string? search, CancellationToken ct)
    {
        var data = await ReadAsync(ct).ConfigureAwait(false);
        var limit = options.MaxTimelineItems;
        var runs = data.Runs.Where(r => r.StartedUtc <= to && (r.CompletedUtc is null || r.CompletedUtc >= from)
            && DashboardBackend.Matches(search, r.JobName, r.JobGroup, r.TriggerName, r.TriggerGroup)).ToArray();
        var forecast = await ForecastAsync(from, to, Math.Max(1, limit - runs.Length), null, null, search, ct).ConfigureAwait(false);
        var headers = data.Triggers.ToDictionary(t => (t.Group, t.Name));
        var scheduled = new List<ScheduledOccurrence>();
        foreach (var f in forecast.Items.Take(Math.Max(0, limit - runs.Length)))
        {
            if (!headers.TryGetValue((f.Group, f.Name), out var t)) continue;
            scheduled.Add(new(DashboardBackend.Identity(target.Name, f.Group, f.Name, f.Time.ToString("O")), target.Name,
                t.JobGroup, t.JobName, f.Group, f.Name, f.Time, t.State));
        }

        return new(runs.Take(limit).ToArray(), scheduled.OrderBy(f => f.FireUtc).ToArray(), data.Captured,
            forecast.Truncated || runs.Length + forecast.Items.Length > limit, data.Coverage)
        {
            Jobs = data.Jobs.Take(limit).ToArray(),
            Triggers = data.Triggers.Take(limit).ToArray(),
            InventoryTruncated = data.Jobs.Length > limit || data.Triggers.Length > limit
        };
    }
}

internal sealed class Quartz3View
{
    private readonly string _key;
    private readonly BridgeSnapshot _data;
    private readonly int _pageSize;

    internal Quartz3View(string key, BridgeSnapshot data, int pageSize)
    {
        _key = key;
        _data = data;
        _pageSize = pageSize;
        Runs = data.Runs.Select(r => new DashboardExecution(
            DashboardBackend.Identity(key, r.Node, r.FireId, r.Start.ToString("O"), r.Attempt.ToString()), key,
            r.JobName, r.JobGroup, r.Start, r.End, r.Failed)
        {
            InstanceId = r.Node,
            Status = r.End is null ? "Running" : r.Cancelled ? "Cancelled" : r.Failed ? "Failed" : "Completed",
            FireInstanceId = r.FireId,
            TriggerGroup = r.TriggerGroup,
            TriggerName = r.TriggerName,
            ScheduledUtc = r.Scheduled,
            IsManualRun = r.TriggerGroup == SchedulerDashboardCommands.ManualRunTriggerGroup
        }).OrderByDescending(r => r.StartedUtc).ToArray();

        Triggers = data.Triggers.Select(t => new TriggerSummary(t.Group, t.Name, t.JobGroup, t.JobName, t.State, t.Next, t.Previous)
        {
            IsManualRun = t.Group == SchedulerDashboardCommands.ManualRunTriggerGroup,
            ScheduleDescription = Schedule(t)
        }).OrderBy(t => t.Group, StringComparer.Ordinal).ThenBy(t => t.Name, StringComparer.Ordinal).ToArray();

        var byJob = Triggers.ToLookup(t => (t.JobGroup, t.JobName));
        var executions = Runs.ToLookup(r => (r.JobGroup, r.JobName));
        Jobs = data.Jobs.Select(j =>
        {
            var triggers = byJob[(j.Group, j.Name)].ToArray();
            var runs = executions[(j.Group, j.Name)];
            return DashboardBackend.SummarizeJob(new(j.Group, j.Name, j.Description, j.Durable, j.Recovery),
                triggers, runs.Count(r => r.CompletedUtc is null), runs.FirstOrDefault(r => r.CompletedUtc is not null));
        }).OrderBy(j => j.Group, StringComparer.Ordinal).ThenBy(j => j.Name, StringComparer.Ordinal).ToArray();
    }

    internal JobSummary[] Jobs { get; }
    internal TriggerSummary[] Triggers { get; }
    internal DashboardExecution[] Runs { get; }
    internal DateTimeOffset Captured => _data.Captured;
    internal string Coverage => $"Quartz 3 connector. Up to 500 completions observed on this node since {_data.ObservedSince.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC.";
    internal DashboardOverview Overview() => new(new(_key, _data.Status), Jobs.Length, Triggers.Length,
        Triggers.Where(t => t.NextFireTimeUtc is not null && t.State is "Normal" or "Blocked").OrderBy(t => t.NextFireTimeUtc).Take(5).ToArray())
    { LateTriggers = Triggers.Count(t => t.State is "Normal" or "Blocked" && t.NextFireTimeUtc < Captured.AddMinutes(-1)) };

    internal SchedulerDetails Details(bool canOperate, string liveMode) => new(new(_key, _data.Status), _data.Node, _data.Version, _data.Store,
        _data.Persistent, _data.Clustered, _data.Concurrency, [new(_data.Node, _data.Status, null, true)],
        new(canOperate, false, true, true, Coverage, liveMode));

    private DashboardPage<T> Page<T>(IEnumerable<T> rows, int skip, int? take = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        var size = take ?? _pageSize;
        var page = rows.Skip(skip).Take(size + 1).ToArray();
        return new(page.Take(size).ToArray(), page.Length > size, skip, size);
    }

    private static bool Matches(string? name, string? group, string? state, string n, string g, string s) =>
        DashboardBackend.Matches(name, n) && (string.IsNullOrWhiteSpace(group) || g == group)
        && (string.IsNullOrWhiteSpace(state) || string.Equals(s, state, StringComparison.OrdinalIgnoreCase));

    internal DashboardPage<JobSummary> JobPage(string? name, string? group, string? state, int skip) =>
        Page(Jobs.Where(j => Matches(name, group, state, j.Name, j.Group, j.State)), skip);

    internal DashboardPage<TriggerSummary> TriggerPage(string? name, string? group, string? state, int skip) =>
        Page(Triggers.Where(t => Matches(name, group, state, t.Name, t.Group, t.State)), skip);

    internal DashboardHistory History(ExecutionFilter f, int take)
    {
        if (f.FromUtc > f.ToUtc) throw new ArgumentException("History range is reversed.");
        var rows = Runs.Where(r => r.CompletedUtc is not null && !(r.StartedUtc < f.FromUtc || r.StartedUtc > f.ToUtc)
            && (!f.FailedOnly || r.IsError) && (f.JobGroup is null || f.JobGroup == r.JobGroup) && (f.JobName is null || f.JobName == r.JobName)
            && (f.TriggerGroup is null || f.TriggerGroup == r.TriggerGroup) && (f.TriggerName is null || f.TriggerName == r.TriggerName)
            && (f.InstanceId is null || f.InstanceId == r.InstanceId) && DashboardBackend.Matches(f.Search, r.JobName, r.JobGroup, r.TriggerName, r.TriggerGroup));
        return new(Page(rows, f.Skip, take), true, Coverage, null);
    }

    internal JobDetails? Job(string group, string name)
    {
        var job = _data.Jobs.FirstOrDefault(j => j.Group == group && j.Name == name);
        if (job is null) return null;
        return new(Jobs.First(j => j.Group == group && j.Name == name), job.Type, job.Exclusive, job.Persist,
            Triggers.Where(t => t.JobGroup == group && t.JobName == name).ToArray(), new Dictionary<string, string>(), [], "");
    }

    private static string Schedule(BridgeTrigger t) => t.Kind switch
    {
        "Cron" => $"{t.Cron} · {t.Zone}",
        "Simple" => $"Every {t.Seconds} seconds",
        _ => t.Kind
    };

    internal TriggerDetails? Trigger(string group, string name)
    {
        var t = _data.Triggers.FirstOrDefault(x => x.Group == group && x.Name == name);
        if (t is null) return null;
        return new(Triggers.First(x => x.Group == group && x.Name == name), new()
        {
            Name = t.Name,
            Group = t.Group,
            JobName = t.JobName,
            JobGroup = t.JobGroup,
            Description = t.Description,
            Kind = t.Kind,
            StartUtc = t.Start,
            EndUtc = t.End,
            CalendarName = t.Calendar,
            TimeZoneId = t.Zone ?? "UTC",
            Priority = t.Priority,
            CronExpression = t.Cron ?? "",
            IntervalSeconds = t.Seconds ?? 0,
            RepeatCount = t.RepeatCount ?? 0,
            Misfire = t.Misfire.ToString()
        }, [], false, Schedule(t));
    }

    internal IReadOnlyList<CalendarDetails> Calendars() => _data.Calendars.Select(c =>
        new CalendarDetails(new() { Name = c, Kind = "Quartz 3" }, _data.Triggers.Where(t => t.Calendar == c)
            .Join(Triggers, t => (t.Group, t.Name), t => (t.Group, t.Name), (_, summary) => summary).ToArray(), false)).ToArray();
}
