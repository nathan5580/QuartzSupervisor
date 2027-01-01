using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using QuartzSupervisor.Integration;

namespace QuartzSupervisor.Dashboard.Services;

/// <summary>Per-circuit scheduler selection and host/path-base aware dashboard links.</summary>
public sealed class DashboardContext
{
    private readonly NavigationManager _navigation;
    private readonly QuartzSupervisorOptions _options;
    private readonly ISchedulerDashboardAccess _access;
    private readonly string _applicationPath;
    private string schedulerName = "";
    private long _selectionRevision;

    public DashboardContext(NavigationManager navigation, IHttpContextAccessor http, QuartzSupervisorOptions options,
        ISchedulerDashboardAccess access) : this(navigation, http, options, access, null) { }

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public DashboardContext(NavigationManager navigation, IHttpContextAccessor http, QuartzSupervisorOptions options,
        ISchedulerDashboardAccess access, Microsoft.Extensions.DependencyInjection.IServiceProviderIsService? services)
    {
        ArchiveAvailable = services?.IsService(typeof(ISupervisorStore)) == true;
        _navigation = navigation;
        _options = options;
        _access = access;
        var basePath = new Uri(navigation.BaseUri).AbsolutePath.TrimEnd('/');
        _applicationPath = http.HttpContext?.Request.PathBase.Value
            ?? (basePath.EndsWith(options.Path, StringComparison.OrdinalIgnoreCase) ? basePath[..^options.Path.Length] : basePath);
        SynchronizeSelection();
    }

    public string SchedulerName
    {
        get => schedulerName;
        set
        {
            if (schedulerName == value) return;
            ++_selectionRevision;
            schedulerName = value;
            Changed?.Invoke();
        }
    }

    internal string SkipLink => new Uri(_navigation.Uri).PathAndQuery + "#main-content";
    public string RootPath => _applicationPath + _options.Path;
    internal (string Scheduler, string Id, int Take)? LastIncident { get; set; }
    internal (string Scheduler, string Execution, int Take)? LastOverviewRun { get; set; }
    internal bool ArchiveAvailable { get; }
    internal bool AlertsEnabled => _options.Management.Alerts.Enabled;
    internal ArchiveOptions Archive => _options.Management.Archive;
    public string Title => _options.Title;
    internal DashboardBranding Brand => _options.Appearance;
    internal string BrandPath(string? path) => path is null ? Asset("quartz-mark.svg") :
        path.StartsWith('/') ? _applicationPath + path : path;
    public IReadOnlyList<SchedulerSummary> Schedulers { get; private set; } = [];
    public SchedulerSummary? Selected => Schedulers.FirstOrDefault(x => x.Name == SchedulerName && !x.IsEndpoint);
    public bool ReadOnly => _options.ReadOnly || Selected?.ReadOnly == true;
    private string Page
    {
        get
        {
            var path = new Uri(_navigation.Uri).AbsolutePath.TrimEnd('/');
            return path.StartsWith(RootPath + "/", StringComparison.OrdinalIgnoreCase)
                ? path[(RootPath.Length + 1)..].ToLowerInvariant() : "";
        }
    }

    internal bool IsInsights => Page == "insights";
    internal string EnvironmentOf(SchedulerSummary scheduler) => scheduler.Api is null ? "Local" :
        _options.Management.Apis.FirstOrDefault(a => a.Name == scheduler.Api)?.Environment ?? "Remote";

    public bool ShowDirectory => Page == "schedulers" || ((Page.Length == 0 || IsInsights) && Schedulers.Count > 1
        && !QueryHelpers.ParseQuery(new Uri(_navigation.Uri).Query).ContainsKey("scheduler"));

    public string ActiveSection => IsInsights ? "insights" : ShowDirectory ? "schedulers" : Page switch
    {
        "job" => "jobs",
        "trigger" => "triggers",
        "execution" => "timeline",
        "overview" => "",
        var page => page
    };

    internal string CommandTarget(string scheduler)
    {
        var api = _options.Management.Apis.FirstOrDefault(a => a.Contains(scheduler));
        var environment = api?.Environment ?? (api is not null || _options.Management.RemoteClients.ContainsKey(scheduler) ? "Remote" : "Local");
        return $"{environment} · {scheduler}";
    }

    internal async Task<bool> ConfirmAsync(Microsoft.JSInterop.IJSRuntime js, string scheduler, string title,
        string detail, string action, bool destructive = false)
    {
        if (ReadOnly || SchedulerName != scheduler) return false;
        var revision = _selectionRevision;
        var address = _navigation.Uri;
        return await js.ConfirmAsync(title, detail, action, destructive)
            && revision == _selectionRevision && _navigation.Uri == address && SchedulerName == scheduler && !ReadOnly;
    }

    internal void UpdateSchedulers(IReadOnlyList<SchedulerSummary> schedulers)
    {
        Schedulers = schedulers;
        if (string.IsNullOrWhiteSpace(schedulerName) || ShowDirectory && Selected is null)
        {
            var next = schedulers.FirstOrDefault(s => !s.IsEndpoint)?.Name ?? "";
            if (next != schedulerName) ++_selectionRevision;
            schedulerName = next;
        }
        Changed?.Invoke();
    }
    public event Action? Changed;

    public string Url(string page = "", string? schedulerName = null, IReadOnlyDictionary<string, string?>? query = null)
    {
        page = page.Trim('/');
        if (page.Split('/').Any(segment => segment is "." or "..") || page.Contains('?') || page.Contains('#') || page.Contains('\\'))
            throw new ArgumentException("Page must be a dashboard-relative route.", nameof(page));
        var values = query is null ? new Dictionary<string, string?>() : new Dictionary<string, string?>(query);
        var selected = schedulerName ?? SchedulerName;
        if (!string.IsNullOrWhiteSpace(selected)) values["scheduler"] = selected;
        return QueryHelpers.AddQueryString(RootPath + (page.Length == 0 ? "/" : "/" + page), values);
    }

    public string Asset(string relative) => _applicationPath + "/_content/QuartzSupervisor/" + relative.TrimStart('/');
    internal string FrameworkScript => _applicationPath + "/_framework/blazor.web.js";

    public async Task<bool> CanAsync(DashboardPermission permission, string? schedulerName = null, CancellationToken ct = default)
    {
        try
        {
            if (permission == DashboardPermission.ViewAudit) await _access.AuthorizeAuditAsync(schedulerName ?? SchedulerName, ct);
            else await _access.AuthorizeAsync(schedulerName ?? SchedulerName, permission, ct);
            return true;
        }
        catch (UnauthorizedAccessException) { return false; }
    }

    public void SelectScheduler(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            _navigation.NavigateTo(Url("schedulers", ""));
            return;
        }
        var current = new Uri(_navigation.Uri);
        var page = current.AbsolutePath.StartsWith(RootPath + "/", StringComparison.OrdinalIgnoreCase)
            ? current.AbsolutePath[(RootPath.Length + 1)..] : "";
        var query = QueryHelpers.ParseQuery(current.Query).ToDictionary(pair => pair.Key, pair => (string?)pair.Value.ToString());
        foreach (var key in new[] { "group", "name", "id", "skip", "historySkip", "create", "run", "prepare", "jobGroup", "jobName" }) query.Remove(key);
        if (page == "schedulers") page = "";
        if (page is "job" or "trigger" or "execution") page = page == "job" ? "jobs" : page == "trigger" ? "triggers" : "timeline";
        _navigation.NavigateTo(Url(page, name, query));
    }

    internal void SynchronizeSelection()
    {
        var query = QueryHelpers.ParseQuery(new Uri(_navigation.Uri).Query);
        if (query.TryGetValue("scheduler", out var selected) && !string.IsNullOrWhiteSpace(selected))
        {
            if (schedulerName != selected.ToString()) ++_selectionRevision;
            schedulerName = selected.ToString();
        }
        Changed?.Invoke();
    }
}
