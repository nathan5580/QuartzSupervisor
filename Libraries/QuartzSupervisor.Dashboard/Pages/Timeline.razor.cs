using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using QuartzSupervisor.Dashboard.Services;
using QuartzSupervisor.Integration;

namespace QuartzSupervisor.Dashboard.Pages;

public partial class Timeline : IAsyncDisposable
{
    [Inject] public ISchedulerDashboardQueries Queries { get; set; } = default!;
    [Inject] public ISchedulerDashboardUpdates Updates { get; set; } = default!;
    [Inject] public DashboardContext Context { get; set; } = default!;
    [Inject] public NavigationManager Navigation { get; set; } = default!;
    [Inject] public IJSRuntime JS { get; set; } = default!;
    [SupplyParameterFromQuery(Name = "scheduler")] public string? SchedulerName { get; set; }
    [SupplyParameterFromQuery(Name = "from")] public string? From { get; set; }
    [SupplyParameterFromQuery(Name = "to")] public string? To { get; set; }
    [SupplyParameterFromQuery(Name = "q")] public string? Search { get; set; }
    [SupplyParameterFromQuery(Name = "zone")] public string? Zone { get; set; }
    [SupplyParameterFromQuery(Name = "view")] public string? View { get; set; }
    [SupplyParameterFromQuery(Name = "follow")] public string? Follow { get; set; }
    private readonly CancellationTokenSource _lifetime = new();
    private string _scheduler = "", _search = "", _zone = "utc", _view = "chart";
    private string? _error, _chartError;
    private static readonly (int Minutes, string Label, string Title)[] _ranges =
        [(10, "10m", "10 minutes"), (120, "2h", "2 hours"), (1440, "24h", "24 hours"), (10080, "7d", "7 days")];
    private bool _custom;
    private int _searchVersion;
    private string _draftSearch = "";
    private bool _loading = true, _follow, _inventoryTruncated;
    private int _version;
    private DateTimeOffset _from = DateTimeOffset.UtcNow.AddMinutes(-5), _to = DateTimeOffset.UtcNow.AddMinutes(5);
    private DateTime _inputFrom, _inputTo;
    private TimeZoneInfo _localZone = TimeZoneInfo.Utc;
    private DashboardTimeline? _data, _rendered;
    private bool _initializing;
    private string? _renderedView;
    private IReadOnlyList<JobSummary> _jobs = [];
    private IReadOnlyList<TriggerSummary> _triggers = [];
    private ElementReference _container;
    private IJSObjectReference? _module;
    private DotNetObjectReference<Timeline>? _reference;

    protected override async Task OnParametersSetAsync()
    {
        var parametersVersion = ++_version;
        var name = SchedulerName ?? Context.SchedulerName;
        try
        {
            if (string.IsNullOrEmpty(name)) name = (await Queries.GetSchedulersAsync(_lifetime.Token)).FirstOrDefault()?.Name ?? "";
            if (parametersVersion != _version || _lifetime.IsCancellationRequested) return;
            if (_scheduler != name)
            {
                if (_module is not null && _data is not null) await _module.InvokeVoidAsync("destroy", _container);
                _data = null; _jobs = []; _triggers = []; _chartError = null;
            }
            _scheduler = name;
            if (name.Length == 0) { _loading = false; return; }
            Context.SchedulerName = name;
            _draftSearch = _search = Search ?? ""; _zone = Zone == "local" ? "local" : "utc"; _view = View == "list" ? "list" : "chart"; _follow = Follow == "true";
            if (From is not null && DateTimeOffset.TryParse(From, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var from)) _from = from;
            if (To is not null && DateTimeOffset.TryParse(To, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var to)) _to = to;
            _inputFrom = _from.UtcDateTime; _inputTo = _to.UtcDateTime;
            await LoadAsync();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { _error = L[DashboardErrors.Describe(ex)]; _loading = false; }
    }

    private async Task LoadAsync()
    {
        if (_scheduler.Length == 0) return;
        if (_to <= _from || _to - _from > TimeSpan.FromDays(31)) { _error = L["Choose an end after the start, with a range of at most 31 days."]; _loading = false; return; }
        if (_follow)
        {
            var half = (_to - _from) / 2;
            _from = DateTimeOffset.UtcNow - half;
            _to = _from + half * 2;
        }
        var version = ++_version;
        var scheduler = _scheduler;
        try
        {
            var data = await Queries.GetTimelineAsync(scheduler, _from, _to, _search, _lifetime.Token);
            if (version != _version || _lifetime.IsCancellationRequested) return;
            _data = data; _jobs = data.Jobs; _triggers = data.Triggers;
            _inventoryTruncated = data.InventoryTruncated; _error = null;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { if (version == _version) { _error = L[DashboardErrors.Describe(ex)]; _data = null; _jobs = []; _triggers = []; } }
        finally { if (version == _version) _loading = false; }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_data is null || _initializing || _chartError is not null) return;
        if (_view == _renderedView && (_view == "list" || ReferenceEquals(_rendered, _data))) return;
        try
        {
            if (_module is null)
            {
                _initializing = true;
                _module = await JS.InvokeAsync<IJSObjectReference>("import", Context.Asset("dashboard-timeline.js"));
                _reference = DotNetObjectReference.Create(this);
                var zone = await _module.InvokeAsync<string>("localTimeZone");
                try { _localZone = TimeZoneInfo.FindSystemTimeZoneById(zone); }
                catch (TimeZoneNotFoundException) { _localZone = TimeZoneInfo.Utc; }
                if (View is null && await _module.InvokeAsync<bool>("prefersList")) _view = "list";
                if (!_lifetime.IsCancellationRequested) StateHasChanged();
                return;
            }
            if (_lifetime.IsCancellationRequested || _data is null) return;
            _rendered = _data;
            _renderedView = _view;
            object data = _view == "chart" ? CreateData() : new { visible = false };
            await _module.InvokeVoidAsync("render", _container, data, _reference);
        }
        catch (JSDisconnectedException) { }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (JSException ex)
        {
            _renderedView = null;
            _chartError = ex.Message;
            if (!_lifetime.IsCancellationRequested) StateHasChanged();
        }
        finally { _initializing = false; }
    }

    private IEnumerable<(string Group, string Name)> VisibleJobs() => _jobs.Select(j => (j.Group, j.Name))
        .Concat(_data?.Executions.Select(e => (Group: e.JobGroup, Name: e.JobName)) ?? [])
        .Concat(_data?.Scheduled.Select(e => (Group: e.JobGroup, Name: e.JobName)) ?? [])
        .Distinct().Where(j => Matches(j.Group, j.Name)
            || _triggers.Any(t => t.JobGroup == j.Group && t.JobName == j.Name && Matches(t.Group, t.Name))
            || (_data?.Executions.Any(e => e.JobGroup == j.Group && e.JobName == j.Name && Matches(e.TriggerGroup, e.TriggerName)) ?? false)
            || (_data?.Scheduled.Any(e => e.JobGroup == j.Group && e.JobName == j.Name && Matches(e.TriggerGroup, e.TriggerName)) ?? false))
        .OrderBy(j => j.Group).ThenBy(j => j.Name);
    private bool Matches(string group, string name) => string.IsNullOrWhiteSpace(_search) || $"{group}/{name}".Contains(_search, StringComparison.OrdinalIgnoreCase);
    private static string Lane(string group, string name) => JsonSerializer.Serialize(new[] { group, name });
    private static string TriggerLane(string jobGroup, string jobName, string group, string name) => JsonSerializer.Serialize(new[] { jobGroup, jobName, group, name });
    private object CreateData()
    {
        var groups = new List<object>();
        var items = new List<object>();
        var triggersByJob = _triggers.ToLookup(t => (t.JobGroup, t.JobName));
        var executionsByJob = _data!.Executions.ToLookup(e => (e.JobGroup, e.JobName));
        var scheduledByJob = _data.Scheduled.ToLookup(e => (e.JobGroup, e.JobName));
        foreach (var job in VisibleJobs())
        {
            var lane = Lane(job.Group, job.Name);
            var children = triggersByJob[job].Select(t => (t.Group, t.Name))
                .Concat(executionsByJob[job].Where(e => !string.IsNullOrEmpty(e.TriggerName)).Select(e => (e.TriggerGroup, e.TriggerName)))
                .Concat(scheduledByJob[job].Select(e => (e.TriggerGroup, e.TriggerName))).Distinct().ToArray();
            groups.Add(new { id = lane, name = job.Name, detail = job.Group, url = EntityUrl("job", job.Group, job.Name), nestedGroups = children.Select(t => TriggerLane(job.Group, job.Name, t.Item1, t.Item2)).ToArray(), showNested = false });
            foreach (var trigger in children)
                groups.Add(new { id = TriggerLane(job.Group, job.Name, trigger.Item1, trigger.Item2), name = trigger.Item2, detail = trigger.Item1, url = EntityUrl("trigger", trigger.Item1, trigger.Item2) });
            foreach (var run in executionsByJob[job])
            {
                AddExecution(lane, "job:", run);
                if (!string.IsNullOrEmpty(run.TriggerName)) AddExecution(TriggerLane(job.Group, job.Name, run.TriggerGroup, run.TriggerName), "trigger:", run);
            }
            foreach (var occurrence in scheduledByJob[job])
            {
                AddScheduled(lane, "job:", occurrence);
                AddScheduled(TriggerLane(job.Group, job.Name, occurrence.TriggerGroup, occurrence.TriggerName), "trigger:", occurrence);
            }
        }
        return new
        {
            now = _data!.CapturedUtc,
            start = _from,
            end = _to,
            viewKey = $"{_scheduler}|{_from:O}|{_to:O}",
            zone = _zone,
            follow = _follow,
            visible = _view == "chart",
            groups,
            items,
            scriptUrl = Context.Asset("vendor/vis-timeline/standalone/umd/vis-timeline-graph2d.min.js"),
            styleUrl = Context.Asset("vendor/vis-timeline/styles/vis-timeline-graph2d.min.css")
        };
        void AddExecution(string group, string prefix, DashboardExecution run) => items.Add(new
        {
            id = prefix + run.Id,
            group,
            start = run.StartedUtc,
            end = run.CompletedUtc ?? _data!.CapturedUtc,
            type = "range",
            running = run.CompletedUtc is null,
            className = $"execution-{run.Status.ToLowerInvariant()}{(run.IsManualRun ? " execution-manual" : "")}",
            title = RunTitle(run),
            content = "",
            url = RunUrl(run)
        });
        void AddScheduled(string group, string prefix, ScheduledOccurrence occurrence) => items.Add(new { id = prefix + "scheduled:" + occurrence.Id, group, start = occurrence.FireUtc, type = "point", running = false, className = "execution-scheduled", content = "", title = $"{occurrence.TriggerGroup}/{occurrence.TriggerName} · {Time(occurrence.FireUtc)} · {occurrence.State} · forecast, not a guaranteed run", url = EntityUrl("trigger", occurrence.TriggerGroup, occurrence.TriggerName) });
    }

    private string WindowLabel
    {
        get
        {
            var zone = _zone == "local" ? _localZone : TimeZoneInfo.Utc;
            var start = TimeZoneInfo.ConvertTime(_from, zone);
            var end = TimeZoneInfo.ConvertTime(_to, zone);
            var format = start.Date == end.Date ? "HH:mm:ss" : "dd MMM HH:mm:ss";
            return $"{start:dd MMM HH:mm:ss} – {end.ToString(format)} {(_zone == "local" ? "local" : "UTC")}";
        }
    }

    private async Task SearchAsync()
    {
        var version = ++_searchVersion;
        try { await Task.Delay(300, _lifetime.Token); }
        catch (OperationCanceledException) { return; }
        if (version == _searchVersion) ApplySearch();
    }

    private void ApplySearch()
    {
        ++_searchVersion;
        _search = _draftSearch.Trim();
        NavigateFilters();
    }

    private void ToggleRange()
    {
        _custom = !_custom;
        _inputFrom = _from.UtcDateTime;
        _inputTo = _to.UtcDateTime;
    }

    private void ApplyFilters()
    {
        if (_inputTo <= _inputFrom || _inputTo - _inputFrom > TimeSpan.FromDays(31))
        {
            _error = L["Choose an end after the start, with a range of at most 31 days."];
            return;
        }
        _follow = _custom = false;
        _from = new DateTimeOffset(DateTime.SpecifyKind(_inputFrom, DateTimeKind.Utc));
        _to = new DateTimeOffset(DateTime.SpecifyKind(_inputTo, DateTimeKind.Utc));
        NavigateFilters();
    }
    private void Preset(int minutes)
    {
        _custom = false;
        _to = DateTimeOffset.UtcNow.AddMinutes(Math.Min(minutes / 2, 1440));
        _from = _to.AddMinutes(-minutes);
        NavigateFilters();
    }
    private void ChangeRange(double scale, double shift)
    {
        var span = _to - _from;
        if (span <= TimeSpan.Zero || span > TimeSpan.FromDays(31)) return;
        var half = TimeSpan.FromSeconds(Math.Clamp(span.TotalSeconds * scale, 5, TimeSpan.FromDays(31).TotalSeconds)) / 2;
        var midpoint = Math.Clamp(_from.UtcTicks + (span / 2 + span * shift).Ticks, half.Ticks, DateTimeOffset.MaxValue.Ticks - half.Ticks);
        _from = new DateTimeOffset(midpoint, TimeSpan.Zero) - half;
        _to = _from + half * 2;
        _follow = _custom = false;
        NavigateFilters();
    }
    private void NavigateFilters() => Navigation.NavigateTo(Context.Url("timeline", _scheduler, new Dictionary<string, string?> { ["from"] = _from.ToString("O"), ["to"] = _to.ToString("O"), ["q"] = _search, ["zone"] = _zone, ["view"] = _view, ["follow"] = _follow ? "true" : "false" }), replace: true);
    private void SelectView(string view)
    {
        _view = view;
        _chartError = null;
        NavigateFilters();
    }
    private void FollowNow() { _follow = !_follow; _custom = false; NavigateFilters(); }
    [JSInvokable]
    public Task RangeChanged(string from, string to)
    {
        if (_lifetime.IsCancellationRequested) return Task.CompletedTask;
        if (DateTimeOffset.TryParse(from, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var start) && DateTimeOffset.TryParse(to, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var end))
        { _from = start; _to = end; _follow = false; NavigateFilters(); }
        return Task.CompletedTask;
    }
    private string EntityUrl(string page, string group, string name) => Context.Url(page, _scheduler, new Dictionary<string, string?> { ["group"] = group, ["name"] = name });
    private string RunUrl(DashboardExecution run) => Context.Url("execution", _scheduler, new Dictionary<string, string?> { ["id"] = run.Id });
    private string Time(DateTimeOffset value) => _zone == "local" ? TimeZoneInfo.ConvertTime(value, _localZone).ToString("yyyy-MM-dd HH:mm:ss zzz") : value.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'");
    private string Duration(DashboardExecution run) => DashboardTime.Duration((run.CompletedUtc ?? _data!.CapturedUtc) - run.StartedUtc);
    private string RunTitle(DashboardExecution run) => $"{run.JobGroup}/{run.JobName} · {Time(run.StartedUtc)} · {Duration(run)} · {(run.IsManualRun ? "manual · " : "")}{run.Status}";
    public async ValueTask DisposeAsync()
    {
        ++_version; _lifetime.Cancel();
        if (_module is not null)
        {
            try { await _module.InvokeVoidAsync("destroy", _container); await _module.DisposeAsync(); }
            catch (JSDisconnectedException) { }
            catch (OperationCanceledException) { }
        }
        _reference?.Dispose(); _lifetime.Dispose();
    }
}
