using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Quartz;
using QuartzSupervisor.Dashboard.Hosting;
using QuartzSupervisor.Dashboard.Services;
using QuartzSupervisor.Integration;

namespace QuartzSupervisor.Dashboard;

public static class QuartzSupervisorDashboardExtensions
{
    /// <summary>Register the dashboard in read-only mode with the host's authentication.</summary>
    public static IServiceCollection AddQuartzSupervisor(this IServiceCollection services, Action<QuartzSupervisorOptions>? configure = null)
        => services.AddQuartzSupervisorDashboard(configure);

    public static IServiceCollection AddQuartzSupervisor(this IServiceCollection services, IConfiguration section,
        Action<QuartzSupervisorOptions>? configure = null) => services.AddQuartzSupervisorDashboard(section, configure);

    public static RazorComponentsEndpointConventionBuilder UseQuartzSupervisor(this WebApplication app) => app.UseQuartzSupervisorDashboard();

    public static RazorComponentsEndpointConventionBuilder MapQuartzSupervisor(this IEndpointRouteBuilder endpoints)
        => endpoints.MapQuartzSupervisorDashboard();

    /// <summary>Load the dashboard section from configuration, then apply code-only settings such as the approved job catalog.</summary>
    public static IServiceCollection AddQuartzSupervisorDashboard(this IServiceCollection services, IConfiguration section,
        Action<QuartzSupervisorOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(section);
        return services.AddQuartzSupervisorDashboard(options =>
        {
            options.Load(section);
            configure?.Invoke(options);
        });
    }

    public static IServiceCollection AddQuartzSupervisorDashboard(this IServiceCollection services, Action<QuartzSupervisorOptions>? configure = null)
    {
        var options = new QuartzSupervisorOptions();
        configure?.Invoke(options);
        options.Validate();
        services.AddSingleton(options);
        if (options.ConfigureHistory is { } history) services.Configure(history);
        foreach (var api in options.Management.Apis.Where(a => a.BaseAddress is not null))
        {
            services.AddHttpClient(api.ClientName, client =>
            {
                client.BaseAddress = api.BaseAddress;
                client.Timeout = TimeSpan.FromSeconds(15);
            }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });
        }

        services.AddQuartzSupervisorIntegration(management =>
        {
            management.Alerts = options.Management.Alerts;
            management.Archive = options.Management.Archive;
            management.Telemetry = options.Management.Telemetry;
            management.LiveUpdates = options.Management.LiveUpdates;
            management.InventoryCacheDuration = options.Management.InventoryCacheDuration;
            management.PageSize = options.Management.PageSize;
            management.Logs = options.Management.Logs;
            management.AuditCapacity = options.Management.AuditCapacity;
            management.MaxTimelineItems = options.Management.MaxTimelineItems;
            management.JobTypes.AddRange(options.Management.JobTypes);
            management.Apis.AddRange(options.Management.Apis);
            foreach (var client in options.Management.RemoteClients) management.RemoteClients[client.Key] = client.Value;
            management.AuditSink = options.Management.AuditSink;
            management.RedactDiagnostic = options.Management.RedactDiagnostic;
            options.Management = management;
        });
        services.AddAuthorization();
        services.AddHttpContextAccessor();
        services.AddRazorComponents().AddInteractiveServerComponents();
        services.AddCascadingAuthenticationState();
        services.TryAddSingleton<DashboardMapping>();
        services.AddScoped<DashboardCircuitIdentity>();
        services.AddScoped<CircuitHandler>(provider => provider.GetRequiredService<DashboardCircuitIdentity>());
        services.Replace(ServiceDescriptor.Scoped<ISchedulerDashboardAccess, DashboardAccess>());
        services.AddScoped<DashboardContext>();
        services.AddScoped<DashboardText>();
        services.AddScoped<DashboardBookmarks>();
        return services;
    }

    /// <summary>Reuses a host-configured named HttpClient for the native Quartz API and server-side event stream.</summary>
    public static IServiceCollection AddQuartzSupervisorRemote(this IServiceCollection services, string schedulerName, string httpClientName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schedulerName);
        ArgumentException.ThrowIfNullOrWhiteSpace(httpClientName);
        services.AddQuartzHttpClient(schedulerName, httpClientName);
        services.Configure<SchedulerDashboardOptions>(options => options.RemoteClients[schedulerName] = httpClientName);
        return services;
    }

    /// <summary>Convenience pipeline for API hosts without existing static asset and antiforgery setup.</summary>
    public static RazorComponentsEndpointConventionBuilder UseQuartzSupervisorDashboard(this WebApplication app)
    {
        app.UseAntiforgery();
        app.MapStaticAssets();
        return app.MapQuartzSupervisorDashboard();
    }

    /// <summary>Maps an isolated component app and circuit hub under the configured dashboard prefix.</summary>
    public static RazorComponentsEndpointConventionBuilder MapQuartzSupervisorDashboard(this IEndpointRouteBuilder endpoints)
    {
        var options = endpoints.ServiceProvider.GetRequiredService<QuartzSupervisorOptions>();
        var mapping = endpoints.ServiceProvider.GetRequiredService<DashboardMapping>();
        if (mapping.Endpoints is not null)
            throw new InvalidOperationException("MapQuartzSupervisorDashboard must be called only once per host.");
        mapping.Endpoints = () => endpoints.ServiceProvider.GetRequiredService<EndpointDataSource>().Endpoints;
        var dashboard = endpoints.MapGroup(options.Path).MapRazorComponents<DashboardApp>()
            .AddInteractiveServerRenderMode()
            .WithMetadata(new DashboardEndpointMetadata());
        if (options.RequireAuthentication)
        {
            if (options.AuthenticationSchemes.Length == 0) dashboard.RequireAuthorization();
            else dashboard.RequireAuthorization(new AuthorizeAttribute
            {
                AuthenticationSchemes = string.Join(',', options.AuthenticationSchemes)
            });
        }
        if (options.Roles is { } roles) dashboard.RequireAuthorization(p => p.RequireRole(roles.All));
        if (options.AccessPolicy is { } policy) dashboard.RequireAuthorization(policy);
        return dashboard;
    }
}
