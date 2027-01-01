using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using QuartzSupervisor.Dashboard.Services;
using QuartzSupervisor.Integration;

namespace QuartzSupervisor.Dashboard.Pages;

public partial class Job : IDisposable
{
    [Inject] public ISchedulerDashboardQueries Queries { get; set; } = default!;
    [Inject] public ISchedulerDashboardCommands Commands { get; set; } = default!;
    [Inject] public DashboardContext Context { get; set; } = default!;
    [Inject] public NavigationManager Navigation { get; set; } = default!;
    [Inject] public IJSRuntime JS { get; set; } = default!;
    [SupplyParameterFromQuery(Name = "group")] public string? Group { get; set; }
    [SupplyParameterFromQuery(Name = "name")] public string? Name { get; set; }
    [SupplyParameterFromQuery(Name = "create")] public bool Create { get; set; }
    [SupplyParameterFromQuery(Name = "prepare")] public bool Prepare { get; set; }
    [SupplyParameterFromQuery(Name = "run")] public bool Run { get; set; }
    [SupplyParameterFromQuery(Name = "scheduler")] public string? Scheduler { get; set; }
    [SupplyParameterFromQuery(Name = "historySkip")] public int HistorySkip { get; set; }
    private readonly CancellationTokenSource _lifetime = new();
    private JobDetails? _job;
    private IReadOnlyList<DashboardJobType> _types = [];
    private IReadOnlyList<DashboardExecution> _running = [];
    private DashboardHistory? _history;
    private JobDefinition _draft = new();
    private Dictionary<string, string> _parameters = [];
    private ManualRunReceipt? _receipt;
    private (string Scheduler, string? Group, string? Name, bool Create, bool Prepare)? _identity;
    private bool _loading, _acting, _operate, _admin;
    private string? _error, _message;
    private int _request;
    private IReadOnlyList<DashboardParameter> CreationSchema => _types.FirstOrDefault(x => x.Key == _draft.JobTypeKey)?.Parameters ?? [];
    protected override Task OnParametersSetAsync() => LoadAsync();
    private async Task LoadAsync()
    {
        var identity = (Context.SchedulerName, Group, Name, Create, Prepare);
        var changed = _identity != identity;
        if (changed)
        {
            _identity = identity; _job = null; _history = null; _running = []; _types = [];
            _draft = new(); _parameters = []; _operate = _admin = false; _message = null; _receipt = null;
        }
        var request = ++_request;
        if (string.IsNullOrEmpty(identity.SchedulerName)) return;
        _loading = true; _error = null;
        try
        {
            var operate = await Context.CanAsync(DashboardPermission.Operate, identity.SchedulerName, _lifetime.Token);
            var admin = await Context.CanAsync(DashboardPermission.Administer, identity.SchedulerName, _lifetime.Token);
            var types = Create && admin ? await Queries.GetJobTypesAsync(identity.SchedulerName, _lifetime.Token) : [];
            var job = !Create && !string.IsNullOrEmpty(Name)
                ? await Queries.GetJobAsync(identity.SchedulerName, Group ?? "DEFAULT", Name, _lifetime.Token) : null;
            var running = job is null ? [] : await Queries.GetRunningAsync(identity.SchedulerName, _lifetime.Token);
            var history = job is null ? null : await Queries.GetHistoryAsync(identity.SchedulerName,
                new ExecutionFilter { JobGroup = job.Summary.Group, JobName = job.Summary.Name, Skip = Math.Max(0, HistorySkip) }, _lifetime.Token);
            if (request != _request || identity.SchedulerName != Context.SchedulerName) return;
            _operate = operate; _admin = admin; _types = types; _job = job; _history = history;
            _running = job is null ? [] : running.Where(x => x.JobGroup == job.Summary.Group && x.JobName == job.Summary.Name).ToArray();
            if (job is null || !operate) { _parameters.Clear(); _receipt = null; }
            else if (changed)
            {
                // Use the current job schema only, never values from an old failed execution.
                _parameters = job.ParameterSchema.Where(x => !x.Sensitive && job.Parameters.ContainsKey(x.Name))
                    .ToDictionary(x => x.Name, x => job.Parameters[x.Name]);
            }
            if (string.IsNullOrEmpty(_draft.JobTypeKey) && types.Count > 0) _draft.JobTypeKey = types[0].Key;
            if (!Create && job is null) _error = L["Job not found. Return to Jobs or select another scheduler."];
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (request != _request) return;
            _error = L.Format("Job unavailable. {0}", L[DashboardErrors.Describe(ex)]);
            if (_receipt is not null && ex is not UnauthorizedAccessException)
                _error += " " + L[CommandOutcome.Unknown];
            _operate = _admin = false;
            _job = null; _history = null; _running = []; _types = []; _receipt = null; _parameters.Clear();
        }
        finally { if (request == _request) _loading = false; }
    }
    private void TypeChanged() => _draft.Parameters.Clear();
    private string EntityUrl(string page, string group, string name) => Context.Url(page, query: new Dictionary<string, string?> { ["group"] = group, ["name"] = name });
    private string ExecutionUrl(DashboardExecution execution) => Context.Url("execution", query: new Dictionary<string, string?> { ["id"] = execution.Id });
    private string HistoryUrl(int skip) => Context.Url("job", query: new Dictionary<string, string?> { ["group"] = Group, ["name"] = Name, ["historySkip"] = skip.ToString() });
    private string NewTriggerUrl() => Context.Url("trigger", query: new Dictionary<string, string?> { ["create"] = "true", ["jobGroup"] = _job!.Summary.Group, ["jobName"] = _job.Summary.Name });
    private Task CreateAsync() => ActAsync(async scheduler =>
    {
        await Commands.CreateJobAsync(scheduler, _draft, _lifetime.Token);
        if (scheduler == Context.SchedulerName) Navigation.NavigateTo(EntityUrl("job", _draft.Group, _draft.Name));
    }, "Job created.");
    private async Task RunAsync()
    {
        if (_acting || !_operate || _job is null || Context.ReadOnly || _identity?.Scheduler != Context.SchedulerName) return;
        var job = _job;
        var identity = _identity;
        var scheduler = Context.SchedulerName;
        _acting = true;
        try
        {
            if ((Prepare || _receipt is not null) && !await Context.ConfirmAsync(JS, scheduler, L.Format("Run {0} again?", $"{job.Summary.Group} / {job.Summary.Name}"),
                L.Format("The previous attempt may already have changed data. Start a new run on {0}?", Context.CommandTarget(scheduler)), L["Run now"])) return;
            if (identity != _identity || scheduler != Context.SchedulerName || _lifetime.IsCancellationRequested || !_operate || Context.ReadOnly) return;
            _receipt = null; _message = _error = null;
            var receipt = await ManualRunReceipt.SubmitAsync(Commands, scheduler, new(job.Summary.Group, job.Summary.Name),
                _lifetime.Token, new Dictionary<string, string>(_parameters));
            if (identity == _identity && scheduler == Context.SchedulerName && !_lifetime.IsCancellationRequested)
            {
                _receipt = receipt;
                await LoadAsync();
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { if (identity == _identity) _error = L.Format("Action failed. {0}", L[DashboardErrors.Describe(ex)]); }
        finally
        {
            if (identity == _identity)
                foreach (var field in job.ParameterSchema.Where(x => x.Sensitive)) _parameters.Remove(field.Name);
            _acting = false;
        }
    }
    private bool SchedulesPaused => _job?.Summary.SchedulesPaused == true;
    private Task PauseResumeAsync() => ActAsync(async scheduler =>
    {
        var job = _job!;
        if (SchedulesPaused) await Commands.ResumeJobAsync(scheduler, job.Summary.Group, job.Summary.Name, _lifetime.Token);
        else await Commands.PauseJobAsync(scheduler, job.Summary.Group, job.Summary.Name, _lifetime.Token);
    }, "Job schedule state updated.");
    private async Task DeleteAsync()
    {
        if (_job is null || _acting) return;
        var job = _job.Summary; var scheduler = Context.SchedulerName;
        if (!await Context.ConfirmAsync(JS, scheduler, L.Format("Delete {0}?", $"{job.Group} / {job.Name}"), L.Format("This permanently removes the job and all its triggers from {0}. Running jobs will continue.", Context.CommandTarget(scheduler)), L["Delete job"], true)
            || scheduler != Context.SchedulerName || _lifetime.IsCancellationRequested) return;
        await ActAsync(async selected =>
        {
            if (!await Commands.DeleteJobAsync(selected, job.Group, job.Name, _lifetime.Token)) throw new InvalidOperationException("Job was already removed.");
            if (selected == Context.SchedulerName) Navigation.NavigateTo(Context.Url("jobs"));
        }, "Job deleted.");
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
        catch (Exception ex) { if (identity == _identity) _error = L.Format("Action failed. {0}", L[DashboardErrors.Describe(ex)]); }
        finally { _acting = false; }
    }
    private static string Time(DateTimeOffset? time) => time?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'") ?? "—";
    public void Dispose() { ++_request; _lifetime.Cancel(); _lifetime.Dispose(); }
}
