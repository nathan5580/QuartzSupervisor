using Microsoft.Extensions.Options;
using Quartz;

namespace QuartzSupervisor.Integration;

internal sealed class SchedulerDashboardQueries(DashboardBackend backend, RemoteDirectory directory, ISchedulerDashboardAccess access,
    DashboardAudit audit, DashboardJournal journal, ISchedulerDashboardUpdates updates, IOptions<ExecutionHistoryOptions> historyOptions,
    AlertLedger alerts, SupervisorRecorder recorder) : ISchedulerDashboardQueries
{
    public Task<IReadOnlyList<SchedulerSummary>> GetSchedulersAsync(CancellationToken ct) => SchedulersAsync(false, ct);
    public Task<IReadOnlyList<SchedulerSummary>> RefreshSchedulersAsync(CancellationToken ct) => SchedulersAsync(true, ct);
    private async Task<IReadOnlyList<SchedulerSummary>> SchedulersAsync(bool refresh, CancellationToken ct)
    {
        var result = new List<SchedulerSummary>();
        var discovery = directory.ListAsync(refresh, ct);
        foreach (var scheduler in await backend.LocalAsync(ct).ConfigureAwait(false))
        {
            var name = scheduler.SchedulerName;
            if (directory.Api(name) is not null)
                throw new InvalidOperationException("An API prefix conflicts with a local scheduler name. Change the API alias.");
            try
            {
                await access.AuthorizeAsync(name, DashboardPermission.View, ct).ConfigureAwait(false);
                await backend.Resolve(name, ct).ConfigureAwait(false);
                result.Add(new(name, (await scheduler.GetStatus(ct).ConfigureAwait(false)).ToString()));
            }
            catch (UnauthorizedAccessException) { }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is SchedulerException or HttpRequestException or OperationCanceledException) { result.Add(new(name, "Unavailable")); }
        }
        foreach (var target in await discovery.ConfigureAwait(false))
        {
            try
            {
                await access.AuthorizeAsync(target.Name, DashboardPermission.View, ct).ConfigureAwait(false);
                result.Add(target);
            }
            catch (UnauthorizedAccessException) { }
        }
        return result.OrderBy(x => x.Issue is not null || x.Status == "Unavailable").ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }
    public async Task<IReadOnlyList<DashboardMatch>> SearchAsync(string schedulerName, string search, CancellationToken ct)
    {
        search = DashboardBackend.Text(search, "Search").Trim();
        var target = await backend.Scheduler(schedulerName, DashboardPermission.View, ct).ConfigureAwait(false);
        if (target.Bridge is { } bridge)
        {
            var data = await bridge.ReadAsync(ct).ConfigureAwait(false);
            return data.Jobs.Where(j => DashboardBackend.Matches(search, j.Name)).Take(5)
                .Select(j => new DashboardMatch(schedulerName, "job", j.Group, j.Name))
                .Concat(data.Triggers.Where(t => DashboardBackend.Matches(search, t.Name)).Take(5)
                    .Select(t => new DashboardMatch(schedulerName, "trigger", t.Group, t.Name))).ToArray();
        }

        // Header-only reads avoid loading data maps and per-job histories on every keystroke.
        var jobs = await target.Native.QueryJobs(new JobQuery { Name = NameMatcher<JobKey>.NameContains(search), Take = 5 }, ct).ConfigureAwait(false);
        var triggers = await target.Native.QueryTriggers(new TriggerQuery { Name = NameMatcher<TriggerKey>.NameContains(search), Take = 5 }, ct).ConfigureAwait(false);
        return jobs.Items.Select(j => new DashboardMatch(schedulerName, "job", j.Key.Group, j.Key.Name))
            .Concat(triggers.Items.Select(t => new DashboardMatch(schedulerName, "trigger", t.Key.Group, t.Key.Name))).ToArray();
    }

    public async Task<DashboardOverview> GetOverviewAsync(string schedulerName, CancellationToken ct)
    {
        var target = await backend.Scheduler(schedulerName, DashboardPermission.View, ct).ConfigureAwait(false);
        if (target.Bridge is { } bridge) return (await bridge.ReadAsync(ct).ConfigureAwait(false)).Overview();
        var scheduler = target.Native;
        var jobs = await scheduler.QueryJobs(new JobQuery { Take = 0, IncludeTotalCount = true }, ct).ConfigureAwait(false);
        var triggers = await scheduler.QueryTriggers(new TriggerQuery { Take = PagedQuery.All }, ct).ConfigureAwait(false);
        var late = DateTimeOffset.UtcNow.AddMinutes(-1);
        return new(new(schedulerName, (await scheduler.GetStatus(ct).ConfigureAwait(false)).ToString()), jobs.TotalCount ?? 0, triggers.Items.Count,
            triggers.Items.Where(t => t.NextFireTimeUtc is not null && t.State is TriggerState.Normal or TriggerState.Executing or TriggerState.Blocked)
                .OrderBy(t => t.NextFireTimeUtc).ThenBy(t => t.Key.Group, StringComparer.Ordinal).ThenBy(t => t.Key.Name, StringComparer.Ordinal).Take(5).Select(DashboardBackend.Summary).ToArray())
        { LateTriggers = triggers.Items.Count(t => t.State is TriggerState.Normal or TriggerState.Blocked && t.NextFireTimeUtc < late) };
    }
    public async Task<DashboardPage<JobSummary>> GetJobsAsync(string schedulerName, string? nameFilter, int skip, CancellationToken ct, string? groupFilter = null, string? stateFilter = null)
    {
        var target = await backend.Scheduler(schedulerName, DashboardPermission.View, ct).ConfigureAwait(false);
        if (target.Bridge is { } bridge) return (await bridge.ReadAsync(ct).ConfigureAwait(false)).JobPage(nameFilter, groupFilter, stateFilter, skip);
        var scheduler = target.Native;
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        var size = backend.Options.PageSize;
        var filterState = !string.IsNullOrWhiteSpace(stateFilter);
        var offset = filterState ? 0 : skip;
        var matched = 0;
        var result = new List<JobSummary>(size + 1);
        ILookup<JobKey, TriggerSummary>? triggers = null;
        ILookup<JobKey, FireInstance>? running = null;
        bool more;
        do
        {
            var page = await scheduler.QueryJobs(new JobQuery
            {
                Name = string.IsNullOrWhiteSpace(nameFilter) ? null : NameMatcher<JobKey>.NameContains(nameFilter.Trim()),
                Group = string.IsNullOrWhiteSpace(groupFilter) ? null : GroupMatcher<JobKey>.GroupEquals(groupFilter),
                Skip = offset,
                Take = size
            }, ct).ConfigureAwait(false);
            if (page.Items.Count == 0) { more = false; break; }
            // One header index and one live snapshot, shared across every job and every state-filter page.
            triggers ??= (await scheduler.QueryTriggers(new TriggerQuery { Take = PagedQuery.All }, ct).ConfigureAwait(false))
                .Items.ToLookup(t => t.JobKey, DashboardBackend.Summary);
            running ??= (await scheduler.QueryFireInstances(new FireInstanceQuery { Take = PagedQuery.All }, ct).ConfigureAwait(false))
                .Items.Where(r => r.JobKey is not null).ToLookup(r => r.JobKey!);
            foreach (var job in page.Items)
            {
                var summary = DashboardBackend.SummarizeJob(new(job.Key.Group, job.Key.Name, job.Description, job.Durable, job.RequestsRecovery),
                    triggers[job.Key].ToArray(), running[job.Key].Count(), null);
                if (filterState && !string.Equals(stateFilter, summary.State, StringComparison.OrdinalIgnoreCase)) continue;
                if (filterState && matched++ < skip) continue;
                result.Add(summary);
                if (result.Count > size) break;
            }
            offset += page.Items.Count;
            more = page.HasMore;
        } while (filterState && more && result.Count <= size);

        var rows = result.Take(size).ToArray();
        if (rows.Length > 0) await AddLastResultsAsync(schedulerName, rows, ct).ConfigureAwait(false);
        return new(rows, more || result.Count > size, skip, size);
    }

    private async Task AddLastResultsAsync(string schedulerName, JobSummary[] jobs, CancellationToken ct)
    {
        if (backend.History(schedulerName) is not { } store) return;
        try
        {
            var statuses = await store.QueryJobRunStatuses(new JobRunStatusQuery
            {
                SchedulerName = backend.NativeName(schedulerName),
                Jobs = jobs.Select(j => new JobKey(j.Name, j.Group)).ToHashSet(),
                Take = jobs.Length
            }, ct).ConfigureAwait(false);
            var byJob = statuses.Items.ToDictionary(r => r.Job);
            for (var i = 0; i < jobs.Length; i++)
            {
                if (!byJob.TryGetValue(new JobKey(jobs[i].Name, jobs[i].Group), out var status)) continue;
                jobs[i] = jobs[i] with
                {
                    LastCompletedUtc = status.LastFiredAtUtc + status.LastDuration,
                    LastResult = DashboardBackend.ResultLabel(status.LastResult),
                    LastRunFailed = status.LastResult == JobRunResult.Failed
                };
            }
            return;
        }
        catch (Exception ex) when (ex is NotSupportedException or HttpRequestException or SchedulerException)
        {
            // Older stores may expose history without a job-status endpoint.
        }

        var history = await History(schedulerName, new(), 200, ct).ConfigureAwait(false);
        var recent = history.Page.Items.ToLookup(e => (e.JobGroup, e.JobName));
        for (var i = 0; i < jobs.Length; i++)
        {
            var job = jobs[i];
            var last = recent[(job.Group, job.Name)].FirstOrDefault();
            if (last is null && history.Page.HasMore)
                last = (await History(schedulerName, new() { JobGroup = job.Group, JobName = job.Name }, 1, ct).ConfigureAwait(false)).Page.Items.FirstOrDefault();
            jobs[i] = job with { LastCompletedUtc = last?.CompletedUtc, LastResult = last?.Status, LastRunFailed = last?.IsError };
        }
    }
    public async Task<DashboardPage<TriggerSummary>> GetTriggersAsync(string schedulerName, string? nameFilter, int skip, CancellationToken ct, string? groupFilter = null, string? stateFilter = null)
    {
        var target = await backend.Scheduler(schedulerName, DashboardPermission.View, ct).ConfigureAwait(false);
        if (target.Bridge is { } bridge) return (await bridge.ReadAsync(ct).ConfigureAwait(false)).TriggerPage(nameFilter, groupFilter, stateFilter, skip);
        var scheduler = target.Native;
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        TriggerState? state = null;
        if (!string.IsNullOrWhiteSpace(stateFilter)) state = Enum.TryParse<TriggerState>(stateFilter, true, out var parsed) && Enum.IsDefined(parsed) ? parsed : throw new ArgumentException("Invalid trigger state.");
        var page = await scheduler.QueryTriggers(new TriggerQuery
        {
            Name = string.IsNullOrWhiteSpace(nameFilter) ? null : NameMatcher<TriggerKey>.NameContains(nameFilter.Trim()),
            Group = string.IsNullOrWhiteSpace(groupFilter) ? null : GroupMatcher<TriggerKey>.GroupEquals(groupFilter),
            State = state,
            Skip = skip,
            Take = backend.Options.PageSize
        }, ct).ConfigureAwait(false);
        return new(page.Items.Select(DashboardBackend.Summary).ToArray(), page.HasMore, skip, backend.Options.PageSize);
    }
    public async Task<JobDetails?> GetJobAsync(string schedulerName, string group, string name, CancellationToken ct)
    {
        var target = await backend.Scheduler(schedulerName, DashboardPermission.View, ct).ConfigureAwait(false);
        if (target.Bridge is { } bridge) return (await bridge.ReadAsync(ct).ConfigureAwait(false)).Job(group, name);
        var scheduler = target.Native;
        var job = await scheduler.GetJobDetail(new JobKey(name, group), ct).ConfigureAwait(false);
        if (job is null) return null;
        var catalog = backend.Catalog(job);
        var values = new Dictionary<string, string>();
        foreach (var p in catalog?.Parameters ?? [])
            if (!p.Sensitive && job.JobDataMap.TryGetValue(p.Name, out var value)) values[p.Name] = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "";
        var triggers = await scheduler.QueryTriggers(new TriggerQuery { Job = job.Key, Take = PagedQuery.All }, ct).ConfigureAwait(false);
        var schedules = triggers.Items.Select(DashboardBackend.Summary).ToArray();
        var running = await scheduler.QueryFireInstances(new FireInstanceQuery { Job = job.Key, Take = 0, IncludeTotalCount = true }, ct).ConfigureAwait(false);
        var summaries = new[] { DashboardBackend.SummarizeJob(new(job.Key.Group, job.Key.Name, job.Description, job.Durable, job.RequestsRecovery),
            schedules, running.TotalCount ?? 0, null) };
        await AddLastResultsAsync(schedulerName, summaries, ct).ConfigureAwait(false);
        return new(summaries[0], job.JobType.FullName, job.ConcurrentExecutionDisallowed, job.PersistJobDataAfterExecution, schedules, values,
            catalog?.Parameters ?? [], DashboardBackend.Revision(new { job.Description, job.Durable, job.RequestsRecovery, Type = job.JobType.FullName, Parameters = values }));
    }
    public async Task<TriggerDetails?> GetTriggerAsync(string schedulerName, string group, string name, CancellationToken ct)
    {
        var target = await backend.Scheduler(schedulerName, DashboardPermission.View, ct).ConfigureAwait(false);
        if (target.Bridge is { } bridge) return await bridge.TriggerAsync(group, name, ct).ConfigureAwait(false);
        var scheduler = target.Native;
        var trigger = await scheduler.GetTrigger(new TriggerKey(name, group), ct).ConfigureAwait(false);
        if (trigger is null) return null;
        var definition = DashboardBackend.Definition(trigger);
        var summary = new TriggerSummary(group, name, trigger.JobKey.Group, trigger.JobKey.Name, (await scheduler.GetTriggerState(trigger.Key, ct).ConfigureAwait(false)).ToString(), trigger.NextFireTimeUtc, trigger.PreviousFireTimeUtc)
        { IsManualRun = group == SchedulerDashboardCommands.ManualRunTriggerGroup, ScheduleDescription = DashboardBackend.Schedule(definition) };
        var calendar = trigger.CalendarName is null ? null : await scheduler.GetCalendar(trigger.CalendarName, ct).ConfigureAwait(false);
        return new(summary, definition, DashboardBackend.Occurrences(trigger, calendar, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddYears(5), 10, ct), DashboardBackend.Editable(trigger), DashboardBackend.Schedule(definition));
    }
    public async Task<SchedulerDetails> GetSchedulerDetailsAsync(string schedulerName, CancellationToken ct)
    {
        async Task<bool> Can(DashboardPermission p) { try { await access.AuthorizeAsync(schedulerName, p, ct); return true; } catch (UnauthorizedAccessException) { return false; } }
        var target = await backend.Scheduler(schedulerName, DashboardPermission.View, ct).ConfigureAwait(false);
        if (target.Bridge is { } bridge) return (await bridge.ReadAsync(ct).ConfigureAwait(false)).Details(await Can(DashboardPermission.Operate), updates.GetFreshness(schedulerName).Mode);
        var scheduler = target.Native;
        var metadata = await scheduler.GetMetadata(ct).ConfigureAwait(false);
        var nodes = await scheduler.QueryClusterNodes(ct).ConfigureAwait(false);
        var history = await History(schedulerName, new(), 1, ct).ConfigureAwait(false);
        return new(new(schedulerName, metadata.Status.ToString()), metadata.SchedulerInstanceId, metadata.Version, metadata.JobStoreTypeName, metadata.JobStorePersistent, metadata.JobStoreClustered,
            metadata.ThreadPoolSize, nodes.Select(n => new DashboardNode(n.InstanceId, n.State.ToString(), n.LastCheckInUtc, n.IsCurrentNode)).ToArray(),
            new(await Can(DashboardPermission.Operate), await Can(DashboardPermission.Administer), backend.IsRemote(schedulerName) || metadata.IsProxy, history.Available, history.Description, updates.GetFreshness(schedulerName).Mode));
    }
    public async Task<IReadOnlyList<DashboardExecution>> GetRunningAsync(string schedulerName, CancellationToken ct)
    {
        var target = await backend.Scheduler(schedulerName, DashboardPermission.View, ct).ConfigureAwait(false);
        if (target.Bridge is { } bridge) return (await bridge.ReadAsync(ct).ConfigureAwait(false)).Runs.Where(r => r.CompletedUtc is null).ToArray();
        var scheduler = target.Native;
        var page = await scheduler.QueryFireInstances(new FireInstanceQuery { Take = PagedQuery.All }, ct).ConfigureAwait(false);
        return page.Items.Select(e => backend.Execution(schedulerName, e)).ToArray();
    }
    public async Task<DashboardHistory> GetHistoryAsync(string schedulerName, ExecutionFilter filter, CancellationToken ct)
    {
        var target = await backend.Scheduler(schedulerName, DashboardPermission.View, ct).ConfigureAwait(false);
        var take = filter.Take is { } requested ? Math.Clamp(requested, 1, backend.Options.MaxTimelineItems) : backend.Options.PageSize;
        if (target.Bridge is { } bridge) return (await bridge.ReadAsync(ct).ConfigureAwait(false)).History(filter, take);
        return await History(schedulerName, filter, take, ct).ConfigureAwait(false);
    }
    public async Task<ExecutionStatistics?> GetStatisticsAsync(string schedulerName, DateTimeOffset from, DateTimeOffset to,
        TimeSpan bucketSize, CancellationToken ct)
    {
        if (to <= from || to - from > TimeSpan.FromDays(31) || bucketSize < ExecutionStatisticsQuery.MinimumBucketSize
            || bucketSize > to - from || (to - from) / bucketSize > 1440)
            throw new ArgumentException("Choose a positive range of up to 31 days and at most 1,440 buckets of at least one minute.");
        var target = await backend.Scheduler(schedulerName, DashboardPermission.View, ct).ConfigureAwait(false);
        if (target.Bridge is not null || backend.History(schedulerName) is not { } store
            || !backend.IsRemote(schedulerName) && historyOptions.Value.MaxEntriesPerScheduler == 0) return null;
        try
        {
            return await store.QueryExecutionStatistics(new ExecutionStatisticsQuery
            {
                SchedulerName = backend.NativeName(schedulerName),
                FiredFrom = from,
                FiredBefore = to < DateTimeOffset.MaxValue ? to.AddTicks(1) : null,
                BucketSize = bucketSize
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is NotSupportedException or HttpRequestException or SchedulerException or OperationCanceledException)
        {
            // Older HTTP servers and custom history stores can still provide bounded history pages.
            return null;
        }
    }

    private async Task<DashboardHistory> History(string schedulerName, ExecutionFilter filter, int take, CancellationToken ct, bool overlapping = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(filter.Skip);
        if (filter.FromUtc > filter.ToUtc) throw new ArgumentException("History range is reversed.");
        var store = backend.History(schedulerName);
        var remote = backend.IsRemote(schedulerName);
        var retention = historyOptions.Value.Retention;
        var age = retention.TotalHours >= 1 ? $"{retention.TotalHours:0.##}h"
            : retention.TotalMinutes >= 1 ? $"{retention.TotalMinutes:0.##}m" : $"{retention.TotalSeconds:0.##}s";
        var description = remote ? "The remote Quartz host sets the history retention period."
            : $"Native Quartz history · {age} default retention · up to {historyOptions.Value.MaxEntriesPerScheduler} entries per scheduler. In-memory history clears on restart.";
        if (store is null || (!remote && historyOptions.Value.MaxEntriesPerScheduler == 0)) return new(new([], false, filter.Skip, take), false, description, "Execution history is not enabled for this scheduler.");
        try
        {
            var result = new List<DashboardExecution>();
            int offset = 0, matched = 0;
            // A run can start before the visible range. The native API only filters by start,
            // so bound the lookback and disclose partial coverage instead of scanning a durable store.
            var scanLimit = overlapping ? Math.Max(200, 2 * take) : int.MaxValue;
            bool more;
            do
            {
                var page = await store.QueryExecutions(new ExecutionHistoryQuery
                {
                    SchedulerName = backend.NativeName(schedulerName),
                    SchedulerInstanceId = filter.InstanceId,
                    Job = filter.JobName is not null && filter.JobGroup is not null ? new JobKey(filter.JobName, filter.JobGroup) : null,
                    Trigger = filter.TriggerName is not null && filter.TriggerGroup is not null ? new TriggerKey(filter.TriggerName, filter.TriggerGroup) : null,
                    JobContains = filter.JobGroup is null ? filter.JobName : null,
                    TriggerContains = filter.TriggerGroup is null ? filter.TriggerName : null,
                    FiredFrom = overlapping ? null : filter.FromUtc,
                    FiredBefore = filter.ToUtc is { } end && end < DateTimeOffset.MaxValue ? end.AddTicks(1) : null,
                    Results = filter.FailedOnly ? [JobRunResult.Failed] : null,
                    Skip = offset,
                    Take = Math.Min(200, overlapping ? scanLimit - offset : take + 1)
                }, ct).ConfigureAwait(false);
                foreach (var e in page.Items)
                {
                    if (filter.FromUtc is { } from && (overlapping ? e.FiredAtUtc + e.Duration : e.FiredAtUtc) < from || filter.ToUtc is { } to && e.FiredAtUtc > to || filter.FailedOnly && e.EffectiveResult != JobRunResult.Failed ||
                        filter.JobName is { } job && e.JobName != job || filter.JobGroup is { } group && e.JobGroup != group ||
                        filter.TriggerName is { } trigger && e.TriggerName != trigger || filter.TriggerGroup is { } triggerGroup && e.TriggerGroup != triggerGroup ||
                        !DashboardBackend.Matches(filter.Search, e.JobName, e.JobGroup, e.TriggerName, e.TriggerGroup)) continue;
                    if (matched++ < filter.Skip) continue;
                    result.Add(backend.Execution(schedulerName, e));
                    if (result.Count > take) break;
                }
                offset += page.Items.Count;
                more = page.HasMore && page.Items.Count > 0;
            } while (more && offset < scanLimit && result.Count <= take);
            var partial = more && offset >= scanLimit;
            return new(new(result.Take(take).ToArray(), result.Count > take || partial, filter.Skip, take), true, description,
                partial ? $"The timeline checked the latest {scanLimit} starts through the end of this window. Earlier overlapping runs may be missing." : null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is NotSupportedException or HttpRequestException or SchedulerException or OperationCanceledException)
        { return new(new([], false, filter.Skip, take), false, description, ex is NotSupportedException ? "This target does not expose execution history." : "Execution history is temporarily unavailable; retry after connectivity recovers."); }
    }
    public async Task<DashboardExecution?> GetExecutionAsync(string schedulerName, string id, CancellationToken ct)
    {
        var target = await backend.Scheduler(schedulerName, DashboardPermission.View, ct).ConfigureAwait(false);
        if (target.Bridge is { } bridge) return (await bridge.ReadAsync(ct).ConfigureAwait(false)).Runs.FirstOrDefault(r => r.Id == id);
        var running = (await GetRunningAsync(schedulerName, ct).ConfigureAwait(false)).FirstOrDefault(e => e.Id == id);
        if (running is not null) return running;
        var store = backend.History(schedulerName);
        if (store is null) return null;
        if (id.Length > 8192) return null;
        var parts = id.Split('.');
        if (parts.Length is not (4 or 8)) return null;
        static string Decode(string part)
        {
            var encoded = part.Replace('-', '+').Replace('_', '/');
            return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encoded.PadRight((encoded.Length + 3) / 4 * 4, '=')));
        }
        try { parts = parts.Select(Decode).ToArray(); }
        catch (FormatException) { return null; }
        if (parts[0] != schedulerName) return null;
        if (parts.Length == 4)
        {
            var entry = await store.GetExecution(backend.NativeName(schedulerName), parts[2], ct).ConfigureAwait(false);
            var execution = entry is null ? null : backend.Execution(schedulerName, entry);
            return execution?.Id == id ? execution : null;
        }
        // Rows before 4.4 have no fire-instance ID. Check it when available, and always refuse ambiguous retries.
        if (!DateTimeOffset.TryParseExact(parts[6], "O", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var fired)) return null;
        ExecutionHistoryEntry? match = null;
        var offset = 0;
        while (true)
        {
            var page = await store.QueryExecutions(new ExecutionHistoryQuery
            {
                SchedulerName = backend.NativeName(schedulerName),
                SchedulerInstanceId = parts[1],
                Job = new JobKey(parts[3], parts[2]),
                Trigger = new TriggerKey(parts[5], parts[4]),
                FiredFrom = fired,
                FiredBefore = fired < DateTimeOffset.MaxValue ? fired.AddTicks(1) : null,
                Skip = offset,
                Take = 200
            }, ct).ConfigureAwait(false);
            foreach (var candidate in page.Items)
            {
                if (candidate.SchedulerInstanceId != parts[1] || candidate.JobGroup != parts[2] || candidate.JobName != parts[3] ||
                    candidate.TriggerGroup != parts[4] || candidate.TriggerName != parts[5] || candidate.FiredAtUtc != fired
                    || candidate.FireInstanceId is not null && candidate.FireInstanceId != parts[7]) continue;
                if (match is not null) return null;
                match = candidate;
            }
            if (!page.HasMore || page.Items.Count == 0) break;
            offset += page.Items.Count;
        }
        if (match?.EntryId is { } entryId) match = await store.GetExecution(backend.NativeName(schedulerName), entryId, ct).ConfigureAwait(false);
        return match is null ? null : backend.Execution(schedulerName, match);
    }
    public async Task<DashboardTimeline> GetTimelineAsync(string schedulerName, DateTimeOffset fromUtc, DateTimeOffset toUtc, string? filter, CancellationToken ct)
    {
        if (fromUtc >= toUtc || toUtc - fromUtc > TimeSpan.FromDays(366)) throw new ArgumentException("Timeline range must be positive and at most one year.");
        var target = await backend.Scheduler(schedulerName, DashboardPermission.View, ct).ConfigureAwait(false);
        if (target.Bridge is { } bridge) return await bridge.TimelineAsync(fromUtc, toUtc, filter, ct).ConfigureAwait(false);
        var scheduler = target.Native;
        var limit = backend.Options.MaxTimelineItems;
        var history = await History(schedulerName, new() { FromUtc = fromUtc, ToUtc = toUtc, Search = filter }, limit, ct, overlapping: true).ConfigureAwait(false);
        var running = (await GetRunningAsync(schedulerName, ct).ConfigureAwait(false)).Where(e => e.StartedUtc <= toUtc && DashboardBackend.Matches(filter, e.JobName, e.JobGroup, e.TriggerName, e.TriggerGroup));
        var combined = running.Concat(history.Page.Items).OrderByDescending(e => e.StartedUtc).Take(limit + 1).ToArray();
        var executions = combined.Take(limit).ToArray();
        var scheduled = new List<ScheduledOccurrence>();
        var truncated = history.Page.HasMore || combined.Length > limit;
        var headers = await scheduler.QueryTriggers(new TriggerQuery { Take = limit + 1 }, ct).ConfigureAwait(false);
        var jobs = await scheduler.QueryJobs(new JobQuery { Take = limit + 1 }, ct).ConfigureAwait(false);
        truncated |= headers.HasMore || headers.Items.Count > limit;
        var projectionFrom = fromUtc > DateTimeOffset.UtcNow ? fromUtc : DateTimeOffset.UtcNow;
        var calendars = new Dictionary<string, ICalendar?>(StringComparer.Ordinal);
        foreach (var h in headers.Items.Take(limit))
        {
            if (projectionFrom > toUtc) break;
            if (h.NextFireTimeUtc is null || h.NextFireTimeUtc > toUtc) continue;
            if (h.State is not (TriggerState.Normal or TriggerState.Executing or TriggerState.Blocked) || !DashboardBackend.Matches(filter, h.JobKey.Name, h.JobKey.Group, h.Key.Name, h.Key.Group)) continue;
            var trigger = await scheduler.GetTrigger(h.Key, ct).ConfigureAwait(false);
            if (trigger is null || trigger.NextFireTimeUtc is null) continue;
            ICalendar? calendar = null;
            if (trigger.CalendarName is { } calendarName && !calendars.TryGetValue(calendarName, out calendar))
                calendars[calendarName] = calendar = await scheduler.GetCalendar(calendarName, ct).ConfigureAwait(false);
            var start = trigger.NextFireTimeUtc > projectionFrom ? trigger.NextFireTimeUtc.Value : projectionFrom;
            var times = DashboardBackend.Occurrences(trigger, calendar, start, toUtc, limit - executions.Length - scheduled.Count + 1, ct);
            foreach (var time in times)
            {
                if (executions.Length + scheduled.Count >= limit) { truncated = true; break; }
                scheduled.Add(new(DashboardBackend.Identity(schedulerName, h.Key.Group, h.Key.Name, time.ToString("O")), schedulerName, h.JobKey.Group, h.JobKey.Name, h.Key.Group, h.Key.Name, time, h.State.ToString()));
            }
            if (truncated && executions.Length + scheduled.Count >= limit) break;
        }
        return new(executions, scheduled.OrderBy(x => x.FireUtc).ToArray(), DateTimeOffset.UtcNow, truncated,
            $"{history.Description} Forecasts exclude paused triggers. Past gaps are left empty. {history.Message}")
        {
            Jobs = jobs.Items.Take(limit).Select(j => new JobSummary(j.Key.Group, j.Key.Name, j.Description, j.Durable, j.RequestsRecovery)).ToArray(),
            Triggers = headers.Items.Take(limit).Select(DashboardBackend.Summary).ToArray(),
            InventoryTruncated = jobs.HasMore || jobs.Items.Count > limit || headers.HasMore || headers.Items.Count > limit
        };
    }
    public async Task<IReadOnlyList<DateTimeOffset>> PreviewTriggerAsync(string schedulerName, TriggerDefinition definition, CancellationToken ct)
    {
        var target = await backend.Scheduler(schedulerName, DashboardPermission.View, ct).ConfigureAwait(false);
        var scheduler = target.Native;
        var trigger = DashboardBackend.Build(definition);
        var calendar = definition.CalendarName is null ? null : await scheduler.GetCalendar(definition.CalendarName, ct).ConfigureAwait(false) ?? throw new ArgumentException("Calendar does not exist.");
        return DashboardBackend.Occurrences(trigger, calendar, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddYears(5), 10, ct);
    }
    public async Task<ScheduleComparison?> CompareTriggerAsync(string schedulerName, TriggerDefinition definition, IReadOnlyList<DateTimeOffset> times, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(times);
        if (times.Count > 10 || times.Any(t => t <= DateTimeOffset.MinValue.AddSeconds(1) || t >= DateTimeOffset.MaxValue.AddDays(-1)))
            throw new ArgumentException("Supply at most ten valid preview times.", nameof(times));
        var target = await backend.Scheduler(schedulerName, DashboardPermission.View, ct).ConfigureAwait(false);
        if (target.Bridge is not null || times.Count == 0) return null;
        var scheduler = target.Native;
        var current = new TriggerKey(definition.Name, definition.Group);
        var headers = await scheduler.QueryTriggers(new TriggerQuery
        {
            Job = new JobKey(definition.JobName, definition.JobGroup),
            Take = 26
        }, ct).ConfigureAwait(false);
        var others = headers.Items.Where(t => !t.Key.Equals(current) && t.NextFireTimeUtc is not null
            && t.State is TriggerState.Normal or TriggerState.Blocked or TriggerState.Executing).ToArray();
        var conflicts = new List<ScheduleConflict>();
        var partial = headers.HasMore || others.Length > 25;
        int count = 0;
        var calendars = new Dictionary<string, ICalendar>(StringComparer.Ordinal);
        foreach (var header in others.Take(25))
        {
            ct.ThrowIfCancellationRequested();
            if (header.NextFireTimeUtc > times.Max()) { count++; continue; }
            var trigger = await scheduler.GetTrigger(header.Key, ct).ConfigureAwait(false);
            if (trigger is null || trigger.JobKey != header.JobKey) { partial = true; continue; }
            ICalendar? calendar = null;
            if (trigger.CalendarName is { } name && !calendars.TryGetValue(name, out calendar))
            {
                calendar = await scheduler.GetCalendar(name, ct).ConfigureAwait(false);
                if (calendar is null) { partial = true; continue; }
                calendars[name] = calendar;
            }
            count++;
            foreach (var time in times.Distinct())
            {
                if (time < header.NextFireTimeUtc || trigger.GetFireTimeAfter(time.AddTicks(-1)) != time
                    || calendar?.IsTimeIncluded(time) == false) continue;
                conflicts.Add(new(time, header.Key.Group, header.Key.Name));
            }
        }
        return new(conflicts, count, partial);
    }

    public async Task<IReadOnlyList<TriggerSummary>> PreviewCalendarAsync(string schedulerName, CalendarDefinition definition, CancellationToken ct)
    {
        var target = await backend.Scheduler(schedulerName, DashboardPermission.View, ct).ConfigureAwait(false);
        var scheduler = target.Native;
        var calendar = DashboardBackend.Build(definition);
        var headers = await scheduler.QueryTriggers(new TriggerQuery { CalendarName = definition.Name, Take = PagedQuery.All }, ct).ConfigureAwait(false);
        var result = new List<TriggerSummary>();
        foreach (var header in headers.Items)
        {
            var trigger = await scheduler.GetTrigger(header.Key, ct).ConfigureAwait(false);
            if (trigger is null) continue;
            var times = DashboardBackend.Occurrences(trigger, calendar, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddYears(5), 1, ct);
            result.Add(DashboardBackend.Summary(header) with { NextFireTimeUtc = times.Count == 0 ? null : times[0] });
        }
        return result;
    }
    public async Task<IReadOnlyList<CalendarDetails>> GetCalendarsAsync(string schedulerName, CancellationToken ct)
    {
        var target = await backend.Scheduler(schedulerName, DashboardPermission.View, ct).ConfigureAwait(false);
        if (target.Bridge is { } bridge) return (await bridge.ReadAsync(ct).ConfigureAwait(false)).Calendars();
        var scheduler = target.Native;
        var result = new List<CalendarDetails>();
        foreach (var name in await scheduler.GetCalendarNames(ct).ConfigureAwait(false))
        {
            var calendar = await scheduler.GetCalendar(name, ct).ConfigureAwait(false);
            if (calendar is null) continue;
            var definition = DashboardBackend.Definition(name, calendar);
            var triggers = await scheduler.QueryTriggers(new TriggerQuery { CalendarName = name, Take = PagedQuery.All }, ct).ConfigureAwait(false);
            result.Add(new(definition, triggers.Items.Select(DashboardBackend.Summary).ToArray(), definition.Kind != "Unsupported"));
        }
        return result.OrderBy(x => x.Definition.Name, StringComparer.Ordinal).ToArray();
    }
    public async Task<IReadOnlyList<DashboardLogEntry>> GetLogsAsync(string schedulerName, CancellationToken ct)
    {
        await access.AuthorizeAsync(schedulerName, DashboardPermission.View, ct).ConfigureAwait(false);
        await access.AuthorizeAsync(schedulerName, DashboardPermission.ViewLogs, ct).ConfigureAwait(false);
        var logs = backend.Options.Logs;
        if (backend.IsRemote(schedulerName) && logs.Enabled && logs.Executions)
        {
            try
            {
                var history = await GetHistoryAsync(schedulerName, new ExecutionFilter { Take = Math.Min(500, logs.Capacity) }, ct).ConfigureAwait(false);
                return journal.WithHistory(schedulerName, history);
            }
            catch (Exception ex) when (ex is HttpRequestException or SchedulerException or KeyNotFoundException or TimeoutException)
            {
                // Keep connection diagnostics accessible when the remote scheduler is down.
            }
        }
        return journal.Read(schedulerName);
    }

    public async Task<IReadOnlyList<SupervisorAlert>> GetAlertsAsync(string schedulerName, CancellationToken ct)
    {
        await access.AuthorizeAsync(schedulerName, DashboardPermission.View, ct).ConfigureAwait(false);
        return alerts.Read(schedulerName);
    }

    public async Task<IReadOnlyList<SupervisorRecord>> GetArchiveAsync(ArchiveQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Kind == RecordKind.Audit) await access.AuthorizeAuditAsync(query.Scheduler, ct).ConfigureAwait(false);
        else await access.AuthorizeAsync(query.Scheduler, query.Kind == RecordKind.Log ? DashboardPermission.ViewLogs : DashboardPermission.View, ct).ConfigureAwait(false);
        return await recorder.ReadAsync(query, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DashboardAuditEntry>> GetAuditAsync(string schedulerName, CancellationToken ct)
    {
        await access.AuthorizeAuditAsync(schedulerName, ct).ConfigureAwait(false);
        await backend.Resolve(schedulerName, ct).ConfigureAwait(false);
        return audit.Read(schedulerName);
    }
    public async Task<IReadOnlyList<DashboardJobType>> GetJobTypesAsync(string schedulerName, CancellationToken ct)
    {
        var target = await backend.Scheduler(schedulerName, DashboardPermission.View, ct).ConfigureAwait(false);
        if (target.Bridge is { } bridge) return [];
        return backend.Options.JobTypes.ToArray();
    }
}
