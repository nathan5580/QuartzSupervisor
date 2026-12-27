using Microsoft.Extensions.Configuration;
using Quartz;
using QuartzSupervisor.Integration;

namespace QuartzSupervisor.Dashboard;

/// <summary>Host-owned dashboard configuration. Authentication is required unless explicitly disabled.</summary>
public sealed class QuartzSupervisorOptions
{
    public string Path { get; set; } = "/quartz-supervisor";
    public DashboardBranding Appearance { get; } = new();
    public string Title { get => Appearance.Title; set => Appearance.Title = value; }
    public QuartzSupervisorOptions Branding(Action<DashboardBranding> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(Appearance);
        return this;
    }
    public bool RequireAuthentication { get; set; } = true;
    public bool ReadOnly { get; set; } = true;
    public bool AdministrationEnabled { get; set; }
    public string? AuditPolicy { get; set; }
    public SupervisorRoles? Roles { get; set; }
    internal Action<ExecutionHistoryOptions>? ConfigureHistory { get; private set; }

    /// <summary>Require a named host policy on pages, the SignalR circuit and each operation.</summary>
    public QuartzSupervisorOptions UseAuthorization(string policy)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(policy);
        AccessPolicy = policy;
        RequireAuthentication = true;
        return this;
    }

    /// <summary>Restrict access to the four named roles. Use AllowOperations or AllowAdministration to enable writes.</summary>
    public QuartzSupervisorOptions UseRoles(string viewer = "viewer", string @operator = "operator",
        string administrator = "administrator", string auditor = "auditor")
    {
        Roles = new(viewer, @operator, administrator, auditor);
        return this;
    }

    public QuartzSupervisorOptions AllowOperations(string? policy = null)
    {
        ReadOnly = false;
        if (policy is not null) OperatePolicy = policy;
        return this;
    }

    /// <summary>Enable administration and operations. Without roles or a separate operations
    /// policy, the administration policy also restricts operations.</summary>
    public QuartzSupervisorOptions AllowAdministration(string? policy = null)
    {
        AllowOperations();
        AdministrationEnabled = true;
        if (policy is not null) AdministerPolicy = policy;
        return this;
    }

    public QuartzSupervisorOptions UseLiveUpdates(bool enabled = true)
    {
        Management.LiveUpdates = enabled;
        return this;
    }

    /// <summary>Set limits for local Quartz history. Omit settings to retain the host's choices.</summary>
    public QuartzSupervisorOptions UseExecutionHistory(Action<ExecutionHistoryOptions>? configure = null)
    {
        if (configure is not null) ConfigureHistory += configure;
        return this;
    }
    /// <summary>Registered host authentication schemes. An empty array uses the host default.</summary>
    public string[] AuthenticationSchemes { get; set; } = [];
    /// <summary>Optional ASP.NET Core policy on every page and the SignalR circuit.</summary>
    public string? AccessPolicy { get; set; }
    public string? LogsPolicy { get; set; }
    public QuartzSupervisorOptions Alerts(Action<AlertOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        Management.Alerts.Enabled = true;
        configure(Management.Alerts);
        return this;
    }

    public DashboardLogOptions Logs => Management.Logs;
    public string? ViewPolicy { get; set; }
    public string? OperatePolicy { get; set; }
    public string? AdministerPolicy { get; set; }
    public SchedulerDashboardOptions Management { get; internal set; } = new();

    /// <summary>Discover schedulers at an API, or pin specific names. Omit the URL to reuse a named HttpClient.</summary>
    public QuartzApi AddApi(string name, string? baseAddress = null, params string[] schedulers)
    {
        var api = new QuartzApi(name, baseAddress, schedulers);
        if (Management.Apis.Any(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException($"API '{name}' is already registered.", nameof(name));
        Management.Apis.Add(api);
        return api;
    }

    /// <summary>Accept both "orders": "https://…/quartz-api" and an object with Url, Schedulers, ReadOnly and Events.</summary>
    public void AddApis(IConfiguration section)
    {
        foreach (var item in section.GetChildren())
        {
            var api = AddApi(item.Key, item.Value ?? item["Url"], item.GetSection("Schedulers").Get<string[]>() ?? []);
            api.Environment = item["Environment"];
            api.ReadOnly = item.GetValue<bool>("ReadOnly");
            api.Events = item.GetValue("Events", true);
        }
    }

    internal void Load(IConfiguration section)
    {
        Path = section[nameof(Path)] ?? Path;
        Title = section[nameof(Title)] ?? Title;
        section.GetSection("Branding").Bind(Appearance, options => options.ErrorOnUnknownConfiguration = true);
        RequireAuthentication = section.GetValue(nameof(RequireAuthentication), RequireAuthentication);
        AuthenticationSchemes = section.GetSection(nameof(AuthenticationSchemes)).Get<string[]>() ?? [];
        AccessPolicy = section[nameof(AccessPolicy)];
        ReadOnly = section.GetValue(nameof(ReadOnly), ReadOnly);
        AdministrationEnabled = section.GetValue(nameof(AdministrationEnabled), AdministrationEnabled);
        AuditPolicy = section[nameof(AuditPolicy)];
        Management.InventoryCacheDuration = section.GetValue(nameof(Management.InventoryCacheDuration), Management.InventoryCacheDuration);
        Management.LiveUpdates = section.GetValue(nameof(Management.LiveUpdates), Management.LiveUpdates);
        if (section.GetSection(nameof(Roles)) is { } roles && roles.Exists())
            UseRoles(roles["Viewer"] ?? "viewer", roles["Operator"] ?? "operator",
                roles["Administrator"] ?? "administrator", roles["Auditor"] ?? "auditor");
        ViewPolicy = section[nameof(ViewPolicy)];
        OperatePolicy = section[nameof(OperatePolicy)];
        AdministerPolicy = section[nameof(AdministerPolicy)];
        LogsPolicy = section[nameof(LogsPolicy)];
        Management.PageSize = section.GetValue(nameof(Management.PageSize), Management.PageSize);
        Management.MaxTimelineItems = section.GetValue(nameof(Management.MaxTimelineItems), Management.MaxTimelineItems);
        Management.AuditCapacity = section.GetValue(nameof(Management.AuditCapacity), Management.AuditCapacity);
        section.GetSection("Alerts").Bind(Management.Alerts, options => options.ErrorOnUnknownConfiguration = true);
        section.GetSection("Archive").Bind(Management.Archive, options => options.ErrorOnUnknownConfiguration = true);
        Management.Telemetry = section.GetValue(nameof(Management.Telemetry), Management.Telemetry);
        section.GetSection(nameof(Logs)).Bind(Logs, options => options.ErrorOnUnknownConfiguration = true);
        AddApis(section.GetSection("Apis"));
    }

    internal void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Path);
        Path = Path.TrimEnd('/');
        if (Path.Length == 0 || Path[0] != '/' || Path.Contains("//", StringComparison.Ordinal)
            || Path.Split('/').Skip(1).Any(segment => segment.Length == 0 || segment is "." or ".."
                || segment.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_')))
            throw new ArgumentException("Dashboard Path must be a non-root absolute path with letter, digit, hyphen or underscore segments.");
        Appearance.Validate();
        if (AuthenticationSchemes.Any(scheme => string.IsNullOrWhiteSpace(scheme) || scheme.Contains(',')))
            throw new ArgumentException("Supply individual authentication scheme names.");
        if (!RequireAuthentication && AuthenticationSchemes.Length != 0)
            throw new ArgumentException("Authentication schemes require RequireAuthentication to be enabled.");
        if (Roles is not null && (!RequireAuthentication || Roles.All.Any(string.IsNullOrWhiteSpace)
            || Roles.All.Distinct(StringComparer.OrdinalIgnoreCase).Count() != 4))
            throw new ArgumentException("Role profiles require sign-in and four distinct role names.");
        foreach (var api in Management.Apis)
            if (api.Environment is { } label && (string.IsNullOrWhiteSpace(label) || label.Length > 60 || label.Any(char.IsControl)))
                throw new ArgumentException("Use an environment name with 1 to 60 printable characters.");
        foreach (var policy in new[] { AccessPolicy, ViewPolicy, OperatePolicy, AdministerPolicy, LogsPolicy, AuditPolicy })
            if (policy is not null) ArgumentException.ThrowIfNullOrWhiteSpace(policy);
    }
}

public sealed record SupervisorRoles(string Viewer, string Operator, string Administrator, string Auditor)
{
    internal string[] All => [Viewer, Operator, Administrator, Auditor];
}
