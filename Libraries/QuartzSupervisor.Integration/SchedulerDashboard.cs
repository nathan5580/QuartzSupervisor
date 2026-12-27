using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Quartz;

namespace QuartzSupervisor.Integration;

public sealed record SchedulerSummary(string Name, string Status)
{
    public string? Api { get; init; }
    public string NativeName => Api is null ? Name : Name[(Name.LastIndexOf('/') + 1)..];
    public string? GatewayTarget { get; init; }
    public string? Issue { get; init; }
    public bool ReadOnly { get; init; }
    public bool IsBridge { get; init; }
    public bool SupportsEvents { get; init; } = true;
    public bool IsEndpoint => Api is not null && NativeName.Length == 0;
}
public sealed record JobSummary(string Group, string Name, string? Description, bool Durable, bool RequestsRecovery)
{
    public string State { get; init; } = "Unscheduled";
    public int RunningCount { get; init; }
    public DateTimeOffset? NextFireTimeUtc { get; init; }
    public DateTimeOffset? LastCompletedUtc { get; init; }
    public bool? LastRunFailed { get; init; }
    public string? LastResult { get; init; }
    public bool SchedulesPaused { get; init; }
    public int TriggerCount { get; init; }
}
public sealed record TriggerSummary(string Group, string Name, string JobGroup, string JobName, string State, DateTimeOffset? NextFireTimeUtc, DateTimeOffset? PreviousFireTimeUtc)
{
    public bool IsManualRun { get; init; }
    public string? ScheduleDescription { get; init; }
}
public sealed record DashboardOverview(SchedulerSummary Scheduler, int JobCount, int TriggerCount, IReadOnlyList<TriggerSummary> UpcomingTriggers)
{
    /// <summary>Eligible triggers whose next fire time is over one minute in the past.</summary>
    public int LateTriggers { get; init; }
}
public sealed record DashboardMatch(string Scheduler, string Kind, string Group, string Name);
public sealed record DashboardPage<T>(IReadOnlyList<T> Items, bool HasMore, int Skip, int PageSize);

public interface ISchedulerDashboardQueries
{
    Task<DashboardOverview> GetOverviewAsync(string schedulerName, CancellationToken ct);
    Task<IReadOnlyList<SchedulerSummary>> GetSchedulersAsync(CancellationToken ct);
    Task<IReadOnlyList<SchedulerSummary>> RefreshSchedulersAsync(CancellationToken ct) => GetSchedulersAsync(ct);
    Task<IReadOnlyList<DashboardMatch>> SearchAsync(string schedulerName, string search, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<DashboardMatch>>([]);
    Task<DashboardPage<JobSummary>> GetJobsAsync(string schedulerName, string? nameFilter, int skip, CancellationToken ct, string? groupFilter = null, string? stateFilter = null);
    Task<DashboardPage<TriggerSummary>> GetTriggersAsync(string schedulerName, string? nameFilter, int skip, CancellationToken ct, string? groupFilter = null, string? stateFilter = null);
    Task<JobDetails?> GetJobAsync(string schedulerName, string group, string name, CancellationToken ct);
    Task<TriggerDetails?> GetTriggerAsync(string schedulerName, string group, string name, CancellationToken ct);
    Task<SchedulerDetails> GetSchedulerDetailsAsync(string schedulerName, CancellationToken ct);
    Task<IReadOnlyList<DashboardExecution>> GetRunningAsync(string schedulerName, CancellationToken ct);
    Task<DashboardHistory> GetHistoryAsync(string schedulerName, ExecutionFilter filter, CancellationToken ct);
    Task<ExecutionStatistics?> GetStatisticsAsync(string schedulerName, DateTimeOffset from, DateTimeOffset to, TimeSpan bucketSize, CancellationToken ct) =>
        Task.FromResult<ExecutionStatistics?>(null);
    Task<DashboardExecution?> GetExecutionAsync(string schedulerName, string id, CancellationToken ct);
    Task<DashboardTimeline> GetTimelineAsync(string schedulerName, DateTimeOffset fromUtc, DateTimeOffset toUtc, string? filter, CancellationToken ct);
    Task<IReadOnlyList<DateTimeOffset>> PreviewTriggerAsync(string schedulerName, TriggerDefinition definition, CancellationToken ct);
    Task<ScheduleComparison?> CompareTriggerAsync(string schedulerName, TriggerDefinition definition, IReadOnlyList<DateTimeOffset> times, CancellationToken ct)
        => Task.FromResult<ScheduleComparison?>(null);
    Task<IReadOnlyList<CalendarDetails>> GetCalendarsAsync(string schedulerName, CancellationToken ct);
    Task<IReadOnlyList<TriggerSummary>> PreviewCalendarAsync(string schedulerName, CalendarDefinition definition, CancellationToken ct);
    Task<IReadOnlyList<DashboardLogEntry>> GetLogsAsync(string schedulerName, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<DashboardLogEntry>>([]);
    Task<IReadOnlyList<SupervisorAlert>> GetAlertsAsync(string schedulerName, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<SupervisorAlert>>([]);
    Task<IReadOnlyList<SupervisorRecord>> GetArchiveAsync(ArchiveQuery query, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<SupervisorRecord>>([]);
    Task<IReadOnlyList<DashboardAuditEntry>> GetAuditAsync(string schedulerName, CancellationToken ct);
    Task<IReadOnlyList<DashboardJobType>> GetJobTypesAsync(string schedulerName, CancellationToken ct);
}
public interface ISchedulerDashboardCommands
{
    Task StartSchedulerAsync(string schedulerName, CancellationToken ct);
    Task StandbySchedulerAsync(string schedulerName, CancellationToken ct);
    Task TriggerJobAsync(string schedulerName, string jobGroup, string jobName, CancellationToken ct, IReadOnlyDictionary<string, string>? parameters = null);
    Task PauseJobAsync(string schedulerName, string jobGroup, string jobName, CancellationToken ct);
    Task ResumeJobAsync(string schedulerName, string jobGroup, string jobName, CancellationToken ct);
    Task<bool> DeleteJobAsync(string schedulerName, string jobGroup, string jobName, CancellationToken ct);
    Task PauseTriggerAsync(string schedulerName, string triggerGroup, string triggerName, CancellationToken ct);
    Task ResumeTriggerAsync(string schedulerName, string triggerGroup, string triggerName, CancellationToken ct);
    Task<bool> DeleteTriggerAsync(string schedulerName, string triggerGroup, string triggerName, CancellationToken ct);
    Task CreateJobAsync(string schedulerName, JobDefinition definition, CancellationToken ct);
    Task SaveTriggerAsync(string schedulerName, TriggerDefinition definition, bool replace, CancellationToken ct);
    Task ResetTriggerAsync(string schedulerName, string group, string name, CancellationToken ct);
    Task<bool> InterruptExecutionAsync(string schedulerName, string fireInstanceId, CancellationToken ct);
    Task SaveCalendarAsync(string schedulerName, CalendarDefinition definition, bool replace, CancellationToken ct);
    Task<bool> DeleteCalendarAsync(string schedulerName, string name, CancellationToken ct);
    Task<IReadOnlyList<BulkResult>> BulkJobsAsync(string schedulerName, IReadOnlyList<DashboardKey> keys, string action, CancellationToken ct);
    Task<IReadOnlyList<BulkResult>> BulkTriggersAsync(string schedulerName, IReadOnlyList<DashboardKey> keys, string action, CancellationToken ct);
}
public static class SchedulerDashboardServiceCollectionExtensions
{
    public static IServiceCollection AddQuartzSupervisorIntegration(this IServiceCollection services, Action<SchedulerDashboardOptions>? configure = null)
    {
        services.AddOptions<SchedulerDashboardOptions>().Validate(o => o.PageSize is > 0 and <= 200 && o.MaxTimelineItems is > 0 and <= 10000, "Invalid dashboard bounds.")
            .Validate(o => o.Logs.Capacity is > 0 and <= 100000 && o.AuditCapacity is > 0 and <= 100000
                && o.Logs.Retention > TimeSpan.Zero && Enum.IsDefined(o.Logs.MinimumLevel), "Invalid dashboard log configuration.")
            .Validate(o => o.Apis.Select(api => api.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == o.Apis.Count,
                "Dashboard API names must be distinct.")
            .Validate(o => o.InventoryCacheDuration >= TimeSpan.Zero && o.InventoryCacheDuration <= TimeSpan.FromSeconds(10), "Inventory cache duration must be between zero and ten seconds.")
            .Validate(o => o.Alerts.Valid(), "Check alert intervals, thresholds and quiet hours.")
            .Validate(o => o.Archive.QueueCapacity is > 0 and <= 100000 && o.Archive.Retention >= TimeSpan.FromMinutes(1)
                && o.Archive.Retention <= TimeSpan.FromDays(3650), "Check the archive capacity and retention period.")
            .ValidateOnStart();
        if (configure is not null) services.Configure(configure);
        services.TryAddSingleton(sp => sp.GetRequiredService<IOptions<SchedulerDashboardOptions>>().Value);
        services.AddLogging();
        services.AddHttpClient();
        services.AddQuartzExecutionHistory();
        services.TryAddSingleton<SupervisorRecorder>();
        services.AddHostedService(sp => sp.GetRequiredService<SupervisorRecorder>());
        services.TryAddSingleton<AlertLedger>();
        services.AddHostedService<AlertDelivery>();
        services.TryAddSingleton<RemoteDirectory>();
        services.TryAddSingleton<ISchedulerTargetPolicy>(sp => sp.GetRequiredService<RemoteDirectory>());
        services.TryAddScoped<RemoteConnections>();
        services.TryAddSingleton<TriggerInventoryCache>();
        services.TryAddSingleton<SchedulerDashboardEvents>();
        services.TryAddSingleton<ISchedulerDashboardUpdates>(sp => sp.GetRequiredService<SchedulerDashboardEvents>());
        services.TryAddSingleton<SchedulerDashboardListenerRegistration>();
        services.AddHostedService<SchedulerDashboardObserver>();
        services.AddHostedService<SupervisorMonitor>();
        services.TryAddSingleton<DashboardJournal>();
        services.TryAddSingleton<DashboardAudit>();
        services.TryAddScoped<ISchedulerDashboardAccess, TrustedDashboardAccess>();
        services.TryAddScoped<DashboardBackend>();
        services.TryAddScoped<ISchedulerDashboardQueries, SchedulerDashboardQueries>();
        services.TryAddScoped<ISchedulerDashboardCommands, SchedulerDashboardCommands>();
        return services;
    }
}
internal sealed class TrustedDashboardAccess : ISchedulerDashboardAccess
{
    public ValueTask<string> AuthorizeAsync(string schedulerName, DashboardPermission permission, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult("trusted-host");
    }
}
