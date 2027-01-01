using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using QuartzSupervisor.Dashboard.Services;
using QuartzSupervisor.Integration;

namespace QuartzSupervisor.Dashboard.Pages;

public partial class Overview : IDisposable
{
    [Inject] public ISchedulerDashboardQueries Queries { get; set; } = default!;
    [Inject] public ISchedulerDashboardCommands Commands { get; set; } = default!;
    [Inject] public ISchedulerDashboardUpdates Updates { get; set; } = default!;
    [Inject] public DashboardContext Context { get; set; } = default!;
    [Inject] public IJSRuntime JS { get; set; } = default!;
    [Inject] private NavigationManager Navigation { get; set; } = default!;
    [SupplyParameterFromQuery(Name = "period")] private string? Period { get; set; }
    [SupplyParameterFromQuery(Name = "activity")] private string? ActivityFilter { get; set; }
    [SupplyParameterFromQuery(Name = "scheduler")] public string? SchedulerName { get; set; }
    private readonly CancellationTokenSource _lifetime = new();
    private DashboardOverview? _overview;
    private bool _canOperate, _showUpcoming;
    private DashboardHistory? _recent;
    private int _filter, _take = 8, _minutes = 5;
    private DashboardHistory? _chartFailures;
    private readonly Dictionary<string, ElementReference> _runLinks = new(StringComparer.Ordinal);
    private string? _restoreFocus;
    private IReadOnlyList<DashboardExecution> _running = [];
    private DashboardHistory? _failures;
    private string _scheduler = "";
    private string? _error, _message;
    private bool _loading = true, _acting;
    private int _version;
    private DateTimeOffset _captured;

    protected override async Task OnParametersSetAsync()
    {
        ++_version;
        if (Context.ShowDirectory) { _scheduler = ""; return; }
        var name = SchedulerName ?? Context.SchedulerName;
        if (_scheduler != name)
        {
            _overview = null; _message = null; _running = []; _failures = _recent = null;
            _canOperate = _showUpcoming = false; _loading = true; _chartFailures = null; _take = 8;
        }
        var minutes = Period switch { "1h" => 60, "24h" => 1440, _ => 5 };
        var filter = ActivityFilter switch { "running" => 1, "failed" => 2, "chart" => 3, _ => 0 };
        if (filter != _filter || minutes != _minutes)
        {
            _take = 8;
            _chartFailures = null;
        }
        _minutes = minutes;
        _filter = filter;
        _scheduler = name;
        if (Context.LastOverviewRun is { } previous)
        {
            Context.LastOverviewRun = null;
            if (previous.Scheduler == name)
            {
                _restoreFocus = previous.Execution;
                _take = previous.Take;
            }
        }
        if (name.Length == 0) { _loading = false; return; }
        await LoadAsync();
    }

    private void RememberRun(string id) => Context.LastOverviewRun = (_scheduler, id, _take);

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_loading || _lifetime.IsCancellationRequested) return;
        // Keep only references to mounted keys, including after a burst of live events.
        var mounted = Activity.Select(run => run.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var removed in _runLinks.Keys.Where(id => !mounted.Contains(id)).ToArray()) _runLinks.Remove(removed);
        var restore = _restoreFocus;
        _restoreFocus = null;
        if (restore is null || !_runLinks.TryGetValue(restore, out var link)) return;
        try { await link.FocusAsync(); }
        catch (JSDisconnectedException) { }
        catch (JSException) { }
        catch (OperationCanceledException) { }
    }

    private async Task LoadAsync()
    {
        var version = ++_version;
        var scheduler = _scheduler;
        try
        {
            var overview = await Queries.GetOverviewAsync(scheduler, _lifetime.Token);
            var canOperate = await Context.CanAsync(DashboardPermission.Operate, scheduler, _lifetime.Token);
            var running = await Queries.GetRunningAsync(scheduler, _lifetime.Token);
            var recent = await Queries.GetHistoryAsync(scheduler, new(), _lifetime.Token);
            var captured = DateTimeOffset.UtcNow;
            var yesterday = captured.AddDays(-1);
            var failures = !recent.Available || !recent.Page.HasMore
                ? FailuresWithin(recent, captured, 1440)
                : await Queries.GetHistoryAsync(scheduler, new ExecutionFilter { FailedOnly = true, FromUtc = yesterday, ToUtc = captured }, _lifetime.Token);
            var since = captured.AddMinutes(-_minutes);
            // Reuse the fixed 24-hour query unless a truncated page also intersects the chart.
            var chartFailures = _filter != 3 || _minutes == 1440 ? failures
                : failures.Page.HasMore && failures.Page.Items.All(x => x.StartedUtc >= since)
                ? await Queries.GetHistoryAsync(scheduler, new ExecutionFilter { FailedOnly = true, FromUtc = since, ToUtc = captured }, _lifetime.Token)
                : FailuresWithin(failures, captured, _minutes);
            if (version != _version || _lifetime.IsCancellationRequested) return;
            // A firing may finish between the live snapshot and the history read. Give its final result priority.
            var completed = recent.Page.Items.Where(e => e.FireInstanceId is not null)
                .Select(e => (e.InstanceId, e.FireInstanceId, e.StartedUtc)).ToHashSet();
            _running = running.Where(e => !completed.Contains((e.InstanceId, e.FireInstanceId, e.StartedUtc))).ToArray();
            _overview = overview; _canOperate = canOperate; _failures = failures; _recent = recent;
            _chartFailures = chartFailures;
            _captured = captured; _error = null;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (version != _version) return;
            _overview = null; _canOperate = false;
            _error = ex is UnauthorizedAccessException ? "Your account cannot view this scheduler."
                : Context.Selected?.Issue ?? "The scheduler could not be reached. Check the connection and try again.";
        }
        finally { if (version == _version) _loading = false; }
    }

    private async Task RetryAsync()
    {
        try
        {
            if (Context.Selected?.Api is not null) Context.UpdateSchedulers(await Queries.RefreshSchedulersAsync(_lifetime.Token));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
        catch (Exception ex) { _error = L[DashboardErrors.Describe(ex)]; return; }
        await LoadAsync();
    }

    private async Task ChangeStatusAsync()
    {
        if (_overview is null || _acting) return;
        var scheduler = _scheduler;
        var standby = _overview.Scheduler.Status == "Running";
        if (standby && !await Context.ConfirmAsync(JS, scheduler, L.Format("Pause {0}?", Context.CommandTarget(scheduler)), L["Future runs will wait until you restart this scheduler. Active jobs will finish normally."], L["Standby"])) return;
        if (scheduler != _scheduler || _lifetime.IsCancellationRequested) return;
        _acting = true; _message = null;
        try
        {
            if (standby) await Commands.StandbySchedulerAsync(scheduler, _lifetime.Token);
            else await Commands.StartSchedulerAsync(scheduler, _lifetime.Token);
            if (scheduler != _scheduler) return;
            _message = standby ? L["Scheduler is in standby. Running jobs are not cancelled."] : L["Scheduler started."];
            await LoadAsync();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (scheduler == _scheduler) _error = L[CommandOutcome.Explain(ex) == CommandOutcome.Unknown
                ? CommandOutcome.Unknown : "Could not change scheduler status. Check access and refresh."];
        }
        finally { _acting = false; }
    }

    private string ChannelDescription(string mode) => mode switch
    {
        "local" => L["Quartz listeners via SignalR · last refresh"],
        "remote" => L["Remote Quartz events via SignalR · last refresh"],
        _ => L["Periodic refresh · last successful snapshot"]
    };

    private string Count(int count, string noun) => $"{count} {L[L.Singular(count) ? noun : noun + "s"]}";
    internal static DashboardHistory FailuresWithin(DashboardHistory history, DateTimeOffset end, int minutes)
    {
        var start = end.AddMinutes(-minutes);
        var rows = history.Page.Items.Where(e => e.IsError && e.StartedUtc >= start && e.StartedUtc <= end).ToArray();
        return history with { Page = history.Page with { Items = rows, HasMore = false } };
    }

    private void Filter(int index) => SetView(index, _minutes);
    private void ChangePeriod(int minutes) => SetView(_filter, minutes);
    private void SetView(int filter, int minutes)
    {
        // Keep the drill-down in browser history without adding a Back step per filter.
        var uri = Navigation.GetUriWithQueryParameters(new Dictionary<string, object?>
        {
            ["period"] = minutes switch { 60 => "1h", 1440 => "24h", _ => null },
            ["activity"] = filter switch { 1 => "running", 2 => "failed", 3 => "chart", _ => null }
        });
        if (uri != Navigation.Uri) Navigation.NavigateTo(uri, replace: true);
    }
    private DashboardHistory? FilteredHistory => _filter switch { 2 => _failures, 3 => _chartFailures, _ => _recent };
    private string ChartPeriod => _minutes switch { 60 => "1h", 1440 => "24h", _ => "5m" };
    private string Pressed(int index) => _filter == index ? "true" : "false";
    private string FailureCount => _failures?.Available != true ? "—" : _failures.Page.Items.Count + (_failures.Page.HasMore ? "+" : "");
    private IEnumerable<DashboardExecution> AllActivity => _filter switch
    {
        1 => _running,
        2 or 3 => FilteredHistory?.Page.Items ?? [],
        _ => _running.Concat(_recent?.Page.Items ?? []).DistinctBy(e => e.Id)
    };
    private int TotalActivity => AllActivity.Count();
    private IEnumerable<DashboardExecution> Activity => AllActivity.Take(_take);
    private static string Clock(DateTimeOffset? time) => time?.UtcDateTime.ToString("HH:mm:ss") ?? "—";
    private string Day(DateTimeOffset? time) => time?.UtcDateTime.Date == _captured.UtcDateTime.Date ? L["Today"]
        : time?.UtcDateTime.Date == _captured.UtcDateTime.Date.AddDays(1) ? L["Tomorrow"] : time?.UtcDateTime.ToString("dd MMM yyyy", L.Culture) ?? "";
    private string Countdown(DateTimeOffset due)
    {
        var seconds = (long)Math.Ceiling((due - _captured).TotalSeconds);
        return seconds <= 0 ? L["Due"] : seconds < 60 ? $"{L["In"]} {seconds}s" : seconds < 3600 ? $"{L["In"]} {seconds / 60}m {seconds % 60}s"
            : seconds < 86400 ? $"{L["In"]} {seconds / 3600}h {seconds % 3600 / 60}m" : $"{L["In"]} {seconds / 86400}d";
    }
    private string Duration(DashboardExecution run) => DashboardTime.Duration((run.CompletedUtc ?? _captured) - run.StartedUtc);
    private string EntityUrl(string page, string group, string name) => Context.Url(page, _scheduler, new Dictionary<string, string?> { ["group"] = group, ["name"] = name });
    private string RunUrl(DashboardExecution run) => Context.Url("execution", _scheduler, new Dictionary<string, string?> { ["id"] = run.Id });
    private static string Time(DateTimeOffset? time) => time?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'") ?? "Not available";
    public void Dispose() { ++_version; _lifetime.Cancel(); _lifetime.Dispose(); }
}
