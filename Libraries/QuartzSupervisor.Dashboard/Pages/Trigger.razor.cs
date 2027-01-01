using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using QuartzSupervisor.Dashboard.Services;
using QuartzSupervisor.Integration;

namespace QuartzSupervisor.Dashboard.Pages;

public partial class Trigger : IDisposable
{
    [Inject] public ISchedulerDashboardQueries Queries { get; set; } = default!;
    [Inject] public ISchedulerDashboardCommands Commands { get; set; } = default!;
    [Inject] public DashboardContext Context { get; set; } = default!;
    [Inject] public NavigationManager Navigation { get; set; } = default!;
    [Inject] public IJSRuntime JS { get; set; } = default!;
    [SupplyParameterFromQuery(Name = "group")] public string? Group { get; set; }
    [SupplyParameterFromQuery(Name = "name")] public string? Name { get; set; }
    [SupplyParameterFromQuery(Name = "create")] public bool Create { get; set; }
    [SupplyParameterFromQuery(Name = "jobGroup")] public string? JobGroup { get; set; }
    [SupplyParameterFromQuery(Name = "jobName")] public string? JobName { get; set; }
    [SupplyParameterFromQuery(Name = "scheduler")] public string? Scheduler { get; set; }
    [SupplyParameterFromQuery(Name = "historySkip")] public int HistorySkip { get; set; }
    private readonly CancellationTokenSource _lifetime = new();
    private TriggerDetails? _trigger;
    private IReadOnlyList<CalendarDetails> _calendars = [];
    private IReadOnlyList<DateTimeOffset> _preview = [];
    private ScheduleComparison? _comparison;
    private TimeZoneInfo? ReviewZone => _review is { Kind: "Cron" } r ? CronPattern.Zone(r.TimeZoneId) : null;
    private IReadOnlyList<DashboardExecution> _running = [];
    private DashboardHistory? _history;
    private TriggerDefinition _draft = new();
    private TriggerDefinition? _before, _review;
    private DateTime? _start, _end;
    private (string Scheduler, string? Group, string? Name, bool Create, string? JobGroup, string? JobName)? _identity;
    private ElementReference _reviewHeading, _nameField;
    private bool _focusDraft, _focusReview, _moreSettings;
    private bool _loading, _acting, _operate, _admin, _editing;
    private string? _error, _message;
    private int _request;
    private IEnumerable<string> Misfires => _draft.Kind == "Cron"
        ? ["SmartPolicy", "IgnoreMisfires", "FireNow", "DoNothing"]
        : ["SmartPolicy", "IgnoreMisfires", "FireNow", "NextWithRemainingCount", "NextWithExistingCount", "NowWithRemainingCount", "NowWithExistingCount"];
    protected override Task OnParametersSetAsync() => LoadAsync();
    private async Task LoadAsync()
    {
        var identity = (Context.SchedulerName, Group, Name, Create, JobGroup, JobName);
        var changed = _identity != identity;
        if (changed)
        {
            _identity = identity; _trigger = null; _before = _review = null; _preview = [];
            _draft = new() { JobGroup = JobGroup ?? "DEFAULT", JobName = JobName ?? "" };
            _editing = Create; _operate = _admin = false; _message = null; _start = _end = null;
            _history = null; _running = []; _focusDraft = _focusReview = _moreSettings = false;
        }
        var request = ++_request;
        if (string.IsNullOrEmpty(identity.SchedulerName)) return;
        _loading = true; _error = null;
        try
        {
            var operate = await Context.CanAsync(DashboardPermission.Operate, identity.SchedulerName, _lifetime.Token);
            var admin = await Context.CanAsync(DashboardPermission.Administer, identity.SchedulerName, _lifetime.Token);
            var trigger = !Create && !string.IsNullOrEmpty(Name) ? await Queries.GetTriggerAsync(identity.SchedulerName, Group ?? "DEFAULT", Name, _lifetime.Token) : null;
            var calendars = admin ? await Queries.GetCalendarsAsync(identity.SchedulerName, _lifetime.Token) : [];
            var running = trigger is null ? [] : await Queries.GetRunningAsync(identity.SchedulerName, _lifetime.Token);
            var history = trigger is null ? null : await Queries.GetHistoryAsync(identity.SchedulerName,
                new ExecutionFilter { TriggerGroup = trigger.Summary.Group, TriggerName = trigger.Summary.Name, Skip = Math.Max(0, HistorySkip) }, _lifetime.Token);
            if (request != _request || identity.SchedulerName != Context.SchedulerName) return;
            _operate = operate; _admin = admin; _trigger = trigger; _calendars = calendars;
            _history = history;
            _running = trigger is null ? [] : running.Where(x => x.TriggerGroup == trigger.Summary.Group && x.TriggerName == trigger.Summary.Name).ToArray();
            if (!Create && trigger is null) _error = L["Trigger not found. It may have finished or been removed."];
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (request != _request) return;
            _error = L.Format("Trigger unavailable. {0}", L[DashboardErrors.Describe(ex)]);
            _operate = _admin = false;
            _trigger = null; _history = null; _running = []; _calendars = [];
        }
        finally { if (request == _request) _loading = false; }
    }
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!_editing || !_admin || _acting) return;
        if (_focusReview && _review is not null)
        {
            _focusReview = false;
            await _reviewHeading.FocusAsync();
        }
        else if (_focusDraft && _review is null)
        {
            _focusDraft = false;
            await _nameField.FocusAsync();
        }
    }

    private void UseJob(JobSummary job)
    {
        if (!Create || _acting || _review is not null) return;
        _draft.JobGroup = job.Group;
        _draft.JobName = job.Name;
    }
    private void BackToDraft()
    {
        _review = null;
        _focusDraft = true;
    }
    private void BeginEdit()
    {
        if (_trigger is null || !_trigger.Editable) return;
        _before = Copy(_trigger.Definition); _draft = Copy(_trigger.Definition);
        _start = _draft.StartUtc?.UtcDateTime; _end = _draft.EndUtc?.UtcDateTime;
        _review = null; _preview = []; _editing = true; _moreSettings = true; _error = _message = null;
    }
    private void CancelEdit() { _editing = false; _review = null; _preview = []; }
    private void KindChanged() { _draft.Misfire = "SmartPolicy"; _review = null; _preview = []; }
    private async Task PreviewAsync()
    {
        if (_acting) return;
        var identity = _identity; var scheduler = Context.SchedulerName;
        _acting = true; _error = null; _review = null;
        try
        {
            _draft.StartUtc = _start is null ? DateTimeOffset.UtcNow : new DateTimeOffset(DateTime.SpecifyKind(_start.Value, DateTimeKind.Utc));
            _draft.EndUtc = _end is null ? null : new DateTimeOffset(DateTime.SpecifyKind(_end.Value, DateTimeKind.Utc));
            _draft.CalendarName = string.IsNullOrEmpty(_draft.CalendarName) ? null : _draft.CalendarName;
            var review = Copy(_draft);
            var preview = await Queries.PreviewTriggerAsync(scheduler, review, _lifetime.Token);
            if (identity != _identity || scheduler != Context.SchedulerName) return;
            ScheduleComparison? comparison = null;
            if (preview.Count != 0)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(4));
                try { comparison = await Queries.CompareTriggerAsync(scheduler, review, preview, timeout.Token); }
                catch (Exception ex) when (ex is not UnauthorizedAccessException && !_lifetime.IsCancellationRequested) { }
            }
            if (identity != _identity || scheduler != Context.SchedulerName || _lifetime.IsCancellationRequested) return;
            _review = review; _preview = preview; _comparison = comparison; _focusReview = true;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { if (identity == _identity) _error = L.Format("Could not preview the schedule. {0} Check the fields and try again.", L[DashboardErrors.Describe(ex)]); }
        finally { _acting = false; }
    }
    private Task SaveAsync() => ActAsync(async scheduler =>
    {
        var review = _review ?? throw new InvalidOperationException("Preview and review the schedule before saving.");
        await Commands.SaveTriggerAsync(scheduler, review, !Create, _lifetime.Token);
        if (scheduler != Context.SchedulerName || review != _review) return;
        _editing = false; _review = null;
        if (Create) Navigation.NavigateTo(EntityUrl("trigger", review.Group, review.Name));
    }, "Schedule saved. The next fire time reflects Quartz state.");
    private Task PauseResumeAsync() => ActAsync(async scheduler =>
    {
        var trigger = _trigger!;
        if (trigger.Summary.State == "Paused") await Commands.ResumeTriggerAsync(scheduler, trigger.Summary.Group, trigger.Summary.Name, _lifetime.Token);
        else await Commands.PauseTriggerAsync(scheduler, trigger.Summary.Group, trigger.Summary.Name, _lifetime.Token);
    }, "Trigger state updated.");
    private Task ResetAsync() => ActAsync(scheduler => Commands.ResetTriggerAsync(scheduler, _trigger!.Summary.Group, _trigger.Summary.Name, _lifetime.Token),
        "Error state reset. Quartz will reevaluate the trigger. Check the history if it fails again.");
    private async Task DeleteAsync()
    {
        if (_trigger is null || _acting) return;
        var trigger = _trigger.Summary; var scheduler = Context.SchedulerName;
        if (!await Context.ConfirmAsync(JS, scheduler, L.Format("Delete {0}?", $"{trigger.Group} / {trigger.Name}"), L.Format("This permanently removes the trigger from {0}. Its job is also removed if it is non-durable and has no other triggers.", Context.CommandTarget(scheduler)), L["Delete trigger"], true)
            || scheduler != Context.SchedulerName || _lifetime.IsCancellationRequested) return;
        await ActAsync(async selected =>
        {
            if (!await Commands.DeleteTriggerAsync(selected, trigger.Group, trigger.Name, _lifetime.Token)) throw new InvalidOperationException("Trigger was already removed.");
            if (selected == Context.SchedulerName) Navigation.NavigateTo(Context.Url("triggers"));
        }, "Trigger deleted.");
    }
    private async Task ActAsync(Func<string, Task> command, string message)
    {
        if (_acting) return;
        _acting = true; _error = _message = null;
        var identity = _identity; var scheduler = Context.SchedulerName;
        try
        {
            await command(scheduler);
            if (identity == _identity && scheduler == Context.SchedulerName) { _message = L[message]; await LoadAsync(); }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { if (identity == _identity) _error = L.Format("Action failed. {0} Your draft was kept. If the schedule changed, close the editor, refresh and reapply your changes.", L[DashboardErrors.Describe(ex)]); }
        finally { _acting = false; }
    }
    private string EntityUrl(string page, string group, string name) => Context.Url(page, query: new Dictionary<string, string?> { ["group"] = group, ["name"] = name });
    private string ExecutionUrl(DashboardExecution execution) => Context.Url("execution", query: new Dictionary<string, string?> { ["id"] = execution.Id });
    private string HistoryUrl(int skip) => Context.Url("trigger", query: new Dictionary<string, string?> { ["group"] = Group, ["name"] = Name, ["historySkip"] = skip.ToString() });
    private static string Time(DateTimeOffset? time) => time?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'") ?? "—";
    private static TriggerDefinition Copy(TriggerDefinition value) => new()
    {
        Group = value.Group,
        Name = value.Name,
        JobGroup = value.JobGroup,
        JobName = value.JobName,
        Kind = value.Kind,
        Description = value.Description,
        CronExpression = value.CronExpression,
        IntervalSeconds = value.IntervalSeconds,
        RepeatCount = value.RepeatCount,
        TimeZoneId = value.TimeZoneId,
        StartUtc = value.StartUtc,
        EndUtc = value.EndUtc,
        Priority = value.Priority,
        CalendarName = value.CalendarName,
        Misfire = value.Misfire,
        Revision = value.Revision
    };
    private IReadOnlyList<(string Label, string Value)> Configuration(TriggerDefinition value) =>
    [
        ("Trigger", $"{value.Group} / {value.Name}"), ("Job", $"{value.JobGroup} / {value.JobName}"), ("Kind", value.Kind == "Simple" ? L["Simple interval"] : L[value.Kind]),
        ("Description", value.Description ?? "—"),
        ("Schedule", value.Kind == "Cron" ? value.CronExpression : value.Kind == "Once" ? L["Once"] : value.Kind == "Simple" ? L.Format("Interval {0} s · repeats {1}", value.IntervalSeconds, value.RepeatCount == -1 ? L["forever"] : value.RepeatCount.ToString(L.Culture)) : L["Unsupported native schedule"]),
        ("Time zone", value.Kind == "Cron" ? value.TimeZoneId : L["UTC (elapsed time)"]), ("Start", Time(value.StartUtc)),
        ("End", value.EndUtc is null ? L["No end"] : Time(value.EndUtc)), ("Priority", value.Priority.ToString(CultureInfo.InvariantCulture)),
        ("Calendar", value.CalendarName ?? L["None"]), ("Misfire policy", value.Misfire)
    ];
    public void Dispose() { ++_request; _lifetime.Cancel(); _lifetime.Dispose(); }
}
