using Microsoft.Extensions.Configuration;
using QuartzSupervisor.Integration;

namespace QuartzSupervisor.Dashboard;

/// <summary>Host-owned dashboard configuration. Authentication is required unless explicitly disabled.</summary>
public sealed class QuartzSupervisorOptions
{
    public string Path { get; set; } = "/quartz-supervisor";
    public string Title { get; set; } = "Quartz Supervisor";
    public bool RequireAuthentication { get; set; } = true;
    public bool ReadOnly { get; set; }
    /// <summary>Registered host authentication schemes. An empty array uses the host default.</summary>
    public string[] AuthenticationSchemes { get; set; } = [];
    /// <summary>Optional ASP.NET Core policy on every page and the SignalR circuit.</summary>
    public string? AccessPolicy { get; set; }
    public string? LogsPolicy { get; set; }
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
            api.ReadOnly = item.GetValue<bool>("ReadOnly");
            api.Events = item.GetValue("Events", true);
        }
    }

    internal void Load(IConfiguration section)
    {
        Path = section[nameof(Path)] ?? Path;
        Title = section[nameof(Title)] ?? Title;
        RequireAuthentication = section.GetValue(nameof(RequireAuthentication), RequireAuthentication);
        AuthenticationSchemes = section.GetSection(nameof(AuthenticationSchemes)).Get<string[]>() ?? [];
        AccessPolicy = section[nameof(AccessPolicy)];
        ReadOnly = section.GetValue(nameof(ReadOnly), ReadOnly);
        ViewPolicy = section[nameof(ViewPolicy)];
        OperatePolicy = section[nameof(OperatePolicy)];
        AdministerPolicy = section[nameof(AdministerPolicy)];
        LogsPolicy = section[nameof(LogsPolicy)];
        Management.PageSize = section.GetValue(nameof(Management.PageSize), Management.PageSize);
        Management.MaxTimelineItems = section.GetValue(nameof(Management.MaxTimelineItems), Management.MaxTimelineItems);
        Management.AuditCapacity = section.GetValue(nameof(Management.AuditCapacity), Management.AuditCapacity);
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
        ArgumentException.ThrowIfNullOrWhiteSpace(Title);
        if (AuthenticationSchemes.Any(scheme => string.IsNullOrWhiteSpace(scheme) || scheme.Contains(',')))
            throw new ArgumentException("Supply individual authentication scheme names.");
        if (!RequireAuthentication && AuthenticationSchemes.Length != 0)
            throw new ArgumentException("Authentication schemes require RequireAuthentication to be enabled.");
        foreach (var policy in new[] { AccessPolicy, ViewPolicy, OperatePolicy, AdministerPolicy, LogsPolicy })
            if (policy is not null) ArgumentException.ThrowIfNullOrWhiteSpace(policy);
    }
}
