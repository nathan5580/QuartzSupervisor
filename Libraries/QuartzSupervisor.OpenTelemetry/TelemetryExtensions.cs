using Microsoft.Extensions.DependencyInjection;
using QuartzSupervisor.Integration;

namespace QuartzSupervisor.OpenTelemetry;

public static class TelemetryExtensions
{
    /// <summary>Use the host's exporters. No OTLP endpoint is selected or contacted by the dashboard.</summary>
    public static IServiceCollection AddQuartzSupervisorTelemetry(this IServiceCollection services)
    {
        services.PostConfigure<SchedulerDashboardOptions>(o => o.Telemetry = true);
        services.AddOpenTelemetry()
            .WithMetrics(metrics => metrics.AddMeter(SupervisorTelemetry.Name))
            .WithTracing(tracing => tracing.AddSource(SupervisorTelemetry.Name));
        return services;
    }
}
