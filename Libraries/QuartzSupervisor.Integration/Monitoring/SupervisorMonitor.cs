using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace QuartzSupervisor.Integration;

/// <summary>Names for a host-owned listener or exporter. Only fixed outcome names and action types are used as metric labels.</summary>
public static class SupervisorTelemetry
{
    public const string Name = "QuartzSupervisor";
    internal static readonly ActivitySource Source = new(Name);
    private static readonly Meter _meter = new(Name);
    internal static readonly Counter<long> Commands = _meter.CreateCounter<long>("quartz.supervisor.commands", "{command}");
    internal static readonly Counter<long> Completions = _meter.CreateCounter<long>("quartz.supervisor.executions", "{execution}");
    internal static readonly Histogram<double> Duration = _meter.CreateHistogram<double>("quartz.supervisor.duration", "s");
    internal static readonly Counter<long> Incidents = _meter.CreateCounter<long>("quartz.supervisor.incidents", "{incident}");

    internal static readonly Counter<long> ArchiveDrops = _meter.CreateCounter<long>("quartz.supervisor.archive.dropped");
    internal static readonly Counter<long> NotificationOverflows = _meter.CreateCounter<long>("quartz.supervisor.notifications.overflow");
    internal static readonly Counter<long> DeliveryFailures = _meter.CreateCounter<long>("quartz.supervisor.notifications.failed");

    internal static void Record(DashboardExecution run, bool traces)
    {
        if (run.CompletedUtc is not { } end || end < run.StartedUtc) return;
        var outcome = run.Status is "Skipped" or "Cancelled" ? run.Status : run.IsError ? "Failed" : "Completed";
        var tag = new KeyValuePair<string, object?>("outcome", outcome);
        Completions.Add(1, tag);
        Duration.Record((end - run.StartedUtc).TotalSeconds, tag);
        if (!traces) return;
        using var activity = Source.StartActivity("quartz.execution", ActivityKind.Internal, default(ActivityContext),
            tags: [tag], startTime: run.StartedUtc);
        activity?.SetStatus(run.IsError ? ActivityStatusCode.Error : ActivityStatusCode.Ok);
        activity?.SetEndTime(end.UtcDateTime);
    }
}

/// <summary>One read-only sampler for the entire process, without a browser identity or any management services.</summary>
internal sealed class SupervisorMonitor(IServiceScopeFactory scopes, IOptions<SchedulerDashboardOptions> options,
    AlertLedger alerts, SupervisorRecorder recorder, ILogger<SupervisorMonitor> logger) : BackgroundService
{
    private sealed class ObservationAccess : ISchedulerDashboardAccess
    {
        public ValueTask<string> AuthorizeAsync(string schedulerName, DashboardPermission permission, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (permission != DashboardPermission.View) throw new UnauthorizedAccessException("Monitoring only reads scheduler status.");
            return ValueTask.FromResult("monitor");
        }
    }

    private readonly Dictionary<string, string> _states = new(StringComparer.Ordinal);
    private readonly HashSet<(string Scheduler, string Id)> _recorded = [];
    private readonly Queue<(string Scheduler, string Id)> _order = [];
    private readonly SchedulerDashboardOptions _config = options.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_config.Alerts.Enabled && !recorder.Enabled && !_config.Telemetry) return;
        using var timer = new PeriodicTimer(_config.Alerts.Interval);
        do
        {
            try { await SampleAsync(stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning("Quartz monitor sampling failed ({ErrorType}).", ex.GetType().Name); }
        } while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    private async Task SampleAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var reader = new ObservationAccess();
        var backend = ActivatorUtilities.CreateInstance<DashboardBackend>(services, reader);
        var queries = ActivatorUtilities.CreateInstance<SchedulerDashboardQueries>(services, backend, reader);
        var targets = await queries.RefreshSchedulersAsync(ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        foreach (var api in targets.Where(s => s.Api is not null && !s.IsEndpoint && s.Issue is null).Select(s => s.Api).Distinct())
            alerts.Availability(api + "/", true, now);
        await Parallel.ForEachAsync(targets, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (target, token) =>
            {
                if (target.Status == "Empty") return;
                if (target.Issue is not null || target.Status == "Unavailable")
                {
                    Offline(target.Name);
                    return;
                }
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                try
                {
                    var name = target.Name;
                    var running = await queries.GetRunningAsync(name, timeout.Token).ConfigureAwait(false);
                    var status = target.Status;
                    int? capacity = null;
                    if (_config.Alerts.Saturation.HasValue)
                    {
                        try
                        {
                            var details = await queries.GetSchedulerDetailsAsync(name, timeout.Token).ConfigureAwait(false);
                            capacity = details.MaxConcurrency;
                            status = details.Summary.Status;
                        }
                        catch (Exception) when (!token.IsCancellationRequested) { }
                    }
                    State(name, status);
                    DashboardHistory? history = null;
                    if (_config.Alerts.Enabled || recorder.CaptureRuns || _config.Telemetry)
                    {
                        try { history = await queries.GetHistoryAsync(name, new ExecutionFilter { Take = 500 }, timeout.Token).ConfigureAwait(false); }
                        catch (Exception) when (!token.IsCancellationRequested) { }
                    }
                    var finished = history?.Page.Items ?? [];
                    alerts.Observe(new(name, status, finished, running, capacity, history?.Available is true,
                        history?.Page.HasMore is true || finished.Count >= 500), now);
                    foreach (var run in finished.Reverse())
                    {
                        var key = (name, run.Id);
                        lock (_recorded)
                        {
                            if (!_recorded.Add(key)) continue;
                            _order.Enqueue(key);
                            while (_order.Count > 50000) _recorded.Remove(_order.Dequeue());
                        }
                        recorder.Execution(run);
                        if (_config.Telemetry && run.CompletedUtc >= _started) SupervisorTelemetry.Record(run, true);
                    }
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    logger.LogDebug("Quartz monitor read unavailable ({ErrorType}).", ex.GetType().Name);
                    Offline(target.Name);
                }
            }).ConfigureAwait(false);
    }

    private readonly DateTimeOffset _started = DateTimeOffset.UtcNow;

    private void Offline(string name)
    {
        State(name, "Unavailable");
        alerts.Availability(name, false, DateTimeOffset.UtcNow);
    }

    private void State(string name, string status)
    {
        lock (_states)
        {
            if (_states.TryGetValue(name, out var previous) && previous == status) return;
            if (_states.Count >= 10000) _states.Remove(_states.Keys.First());
            _states[name] = status;
            recorder.Connection(name, status);
        }
    }
}
