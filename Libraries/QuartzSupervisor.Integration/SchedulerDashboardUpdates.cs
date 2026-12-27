using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Quartz;

namespace QuartzSupervisor.Integration;

public interface ISchedulerDashboardUpdates
{
    event Action<string>? Changed;
    DashboardFreshness GetFreshness(string schedulerName);
}
internal sealed class SchedulerDashboardEvents(ILogger<SchedulerDashboardEvents> logger, DashboardJournal journal, TriggerInventoryCache inventory) : ISchedulerDashboardUpdates, IDisposable
{
    private readonly ConcurrentDictionary<string, byte> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DashboardFreshness> _freshness = new(StringComparer.Ordinal);
    private int started;
    private int draining;
    public event Action<string>? Changed;
    public DashboardFreshness GetFreshness(string schedulerName) => _freshness.GetValueOrDefault(schedulerName) ?? new("snapshot", null, "Waiting for scheduler observation.");
    internal void State(string name, string mode, string? message = null)
    {
        if (!_freshness.TryGetValue(name, out var previous) || previous.Mode != mode)
            journal.Write(name, DashboardLogCategory.Connection, mode switch
            {
                "remote" => "Remote event stream connected",
                "local" => "Scheduler listener connected",
                _ => "Periodic refresh enabled"
            }, level: mode == "snapshot" && message is not null ? LogLevel.Warning : LogLevel.Information);
        _freshness.AddOrUpdate(name, new DashboardFreshness(mode, DateTimeOffset.UtcNow, message), (_, old) => old with { Mode = mode, Message = message, LastUpdatedUtc = DateTimeOffset.UtcNow });
        Notify(name);
    }
    internal void Notify(string name)
    {
        inventory.Invalidate(name);
        _pending[name] = 0;
        if (Interlocked.Exchange(ref started, 1) == 0)
        {
            // A single periodic drain bounds fanout regardless of job throughput.
            drain = new Timer(_ => Drain(), null, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100));
        }
    }
    private Timer? drain;
    private void Drain()
    {
        if (Interlocked.Exchange(ref draining, 1) != 0) return;
        try
        {
            foreach (var name in _pending.Keys)
            {
                if (!_pending.TryRemove(name, out _)) continue;
                _freshness.AddOrUpdate(name, new DashboardFreshness("local", DateTimeOffset.UtcNow, null), (_, old) => old with { LastUpdatedUtc = DateTimeOffset.UtcNow });
                if (Changed is not { } handlers) continue;
                foreach (Action<string> handler in handlers.GetInvocationList())
                    try { handler(name); }
                    catch (Exception ex) { logger.LogWarning("Dashboard subscriber failed ({ErrorType})", ex.GetType().Name); }
            }
        }
        finally { Volatile.Write(ref draining, 0); }
    }
    public void Dispose() => drain?.Dispose();
}
internal sealed class SchedulerDashboardListenerRegistration(SchedulerDashboardEvents events, DashboardJournal journal, IOptions<SchedulerDashboardOptions> options, AlertLedger alerts)
{
    private readonly HashSet<IScheduler> _attached = [];
    public void EnsureAttached(IScheduler scheduler)
    {
        if (!options.Value.LiveUpdates) return;
        lock (_attached)
        {
            if (!_attached.Add(scheduler)) return;
            IListenerManager manager;
            try { manager = scheduler.ListenerManager; }
            catch (NotSupportedException) { return; }
            var listener = new SchedulerDashboardChangeListener(events, journal, alerts);
            try
            {
                manager.AddSchedulerListener(listener);
                manager.AddJobListener(listener, [Matchers.AllJobs()]);
                manager.AddTriggerListener(listener, [Matchers.AllTriggers()]);
                events.State(scheduler.SchedulerName, "local");
            }
            catch { _attached.Remove(scheduler); throw; }
        }
    }
}
internal sealed class SchedulerDashboardObserver(RemoteDirectory directory, SchedulerDashboardListenerRegistration listeners,
    SchedulerDashboardEvents events, IHttpClientFactory clients, IOptions<SchedulerDashboardOptions> options,
    ILogger<SchedulerDashboardObserver> logger, ISchedulerFactory? factory = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.LiveUpdates) return;
        var streams = new Dictionary<string, (CancellationTokenSource Stop, Task Task)>(StringComparer.Ordinal);
        try
        {
            var nextPoll = DateTimeOffset.MinValue;
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (factory is not null)
                        foreach (var scheduler in await factory.GetAllSchedulers(stoppingToken).ConfigureAwait(false)) listeners.EnsureAttached(scheduler);

                    var poll = DateTimeOffset.UtcNow >= nextPoll;
                    foreach (var key in directory.Snapshots())
                    {
                        var freshness = events.GetFreshness(key);
                        if (freshness.LastUpdatedUtc is null || freshness.Mode != "snapshot") events.State(key, "snapshot");
                        else if (poll) events.Notify(key);
                    }
                    if (poll) nextPoll = DateTimeOffset.UtcNow.AddSeconds(10);
                    var targets = directory.Streams().Concat(options.Value.RemoteClients.Select(x => (Key: x.Key, Name: x.Key, Client: x.Value, Gateway: (string?)null)))
                        .ToDictionary(t => t.Key, StringComparer.Ordinal);
                    foreach (var key in streams.Keys.Except(targets.Keys).ToArray())
                    {
                        var old = streams[key];
                        streams.Remove(key);
                        await old.Stop.CancelAsync().ConfigureAwait(false);
                        await old.Task.ConfigureAwait(false);
                        old.Stop.Dispose();
                    }
                    foreach (var (key, name, client, gateway) in targets.Values)
                    {
                        if (streams.ContainsKey(key)) continue;
                        var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                        streams[key] = (stop, ObserveRemote(key, name, client, gateway, stop.Token));
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex) { logger.LogWarning("Dashboard scheduler observation failed ({ErrorType}); retrying", ex.GetType().Name); }
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            await Task.WhenAll(streams.Values.Select(s => s.Task)).ConfigureAwait(false);
            foreach (var stream in streams.Values) stream.Stop.Dispose();
        }
    }
    private async Task ObserveRemote(string name, string nativeName, string clientName, string? gateway, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var client = directory.Api(name) is { } api ? directory.Client(api) : clients.CreateClient(clientName);
                var path = $"schedulers/{Uri.EscapeDataString(nativeName)}/events";
                if (gateway is not null) path += "?target=" + Uri.EscapeDataString(gateway);
                using var request = new HttpRequestMessage(HttpMethod.Get, path);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                if (gateway is not null && (!response.Headers.TryGetValues("Quartz-Target", out var targets)
                    || !targets.SequenceEqual([gateway]))) throw new NotSupportedException("The API did not acknowledge the selected target.");
                if (response.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new NotSupportedException("Target does not serve SSE.");
                events.State(name, "remote"); // Also invalidates after reconnect: native history reconciles events missed in the gap.
                await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await foreach (var item in SseParser.Create(stream).EnumerateAsync(ct).ConfigureAwait(false))
                    events.Notify(name);
                events.State(name, "snapshot", "Remote event stream disconnected; periodic snapshot refresh is active.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                events.State(name, "snapshot", "Remote event stream unavailable; periodic snapshot refresh is active.");
                logger.LogWarning("Dashboard remote event stream for {Scheduler} unavailable ({ErrorType})", name, ex.GetType().Name);
            }
            try { await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            events.Notify(name);
        }
    }
}
internal sealed class SchedulerDashboardChangeListener(SchedulerDashboardEvents events, DashboardJournal journal, AlertLedger alerts) : ISchedulerListener, IJobListener, ITriggerListener
{
    public string Name => nameof(SchedulerDashboardChangeListener);
    public ValueTask JobScheduled(IScheduler scheduler, ITrigger trigger, CancellationToken ct) => Notify(scheduler);
    public ValueTask JobUnscheduled(IScheduler scheduler, TriggerKey triggerKey, CancellationToken ct) => Notify(scheduler);
    public ValueTask TriggerFinalized(IScheduler scheduler, ITrigger trigger, CancellationToken ct) => Notify(scheduler);
    public ValueTask SchedulerError(IScheduler scheduler, SchedulerErrorContext errorContext, CancellationToken ct) => Notify(scheduler);
    public ValueTask TriggerInError(IScheduler scheduler, TriggerKey triggerKey, CancellationToken ct) => Notify(scheduler);
    public ValueTask TriggersInError(IScheduler scheduler, JobKey jobKey, CancellationToken ct) => Notify(scheduler);
    public ValueTask JobInterrupted(IScheduler scheduler, JobKey jobKey, CancellationToken ct) => Notify(scheduler);
    public ValueTask JobInterrupted(IScheduler scheduler, JobKey jobKey, string fireInstanceId, CancellationToken ct) => Notify(scheduler);
    public ValueTask TriggerPaused(IScheduler scheduler, TriggerKey triggerKey, CancellationToken ct) => Notify(scheduler);
    public ValueTask TriggersPaused(IScheduler scheduler, string? triggerGroup, CancellationToken ct) => Notify(scheduler);
    public ValueTask TriggerResumed(IScheduler scheduler, TriggerKey triggerKey, CancellationToken ct) => Notify(scheduler);
    public ValueTask TriggersResumed(IScheduler scheduler, string? triggerGroup, CancellationToken ct) => Notify(scheduler);
    public ValueTask JobAdded(IScheduler scheduler, IJobDetail jobDetail, CancellationToken ct) => Notify(scheduler);
    public ValueTask JobDeleted(IScheduler scheduler, JobKey jobKey, CancellationToken ct) => Notify(scheduler);
    public ValueTask JobPaused(IScheduler scheduler, JobKey jobKey, CancellationToken ct) => Notify(scheduler);
    public ValueTask JobsPaused(IScheduler scheduler, string? jobGroup, CancellationToken ct) => Notify(scheduler);
    public ValueTask JobResumed(IScheduler scheduler, JobKey jobKey, CancellationToken ct) => Notify(scheduler);
    public ValueTask JobsResumed(IScheduler scheduler, string? jobGroup, CancellationToken ct) => Notify(scheduler);
    public ValueTask SchedulerInStandbyMode(IScheduler scheduler, CancellationToken ct) => Notify(scheduler);
    public ValueTask SchedulerStarted(IScheduler scheduler, CancellationToken ct) => Notify(scheduler);
    public ValueTask SchedulerShuttingDown(IScheduler scheduler, CancellationToken ct) => Notify(scheduler);
    public ValueTask SchedulerShutdown(IScheduler scheduler, CancellationToken ct) => Notify(scheduler);
    public ValueTask SchedulingDataCleared(IScheduler scheduler, CancellationToken ct) => Notify(scheduler);
    public ValueTask JobToBeExecuted(IJobExecutionContext context, CancellationToken ct) => Job(context, "Job started");
    public ValueTask JobWasExecuted(IJobExecutionContext context, JobExecutionException? jobException, CancellationToken ct) =>
        (context.Result as JobRunReport)?.Result switch
        {
            _ when context.CancellationToken.IsCancellationRequested => Job(context, "Job cancelled", LogLevel.Warning),
            _ when jobException is not null => Job(context, "Job failed", LogLevel.Error),
            JobRunResult.Failed => Job(context, "Job failed", LogLevel.Error),
            JobRunResult.Cancelled => Job(context, "Job cancelled", LogLevel.Warning),
            JobRunResult.Skipped => Job(context, "Job skipped"),
            _ => Job(context, "Job completed")
        };
    public ValueTask JobExecutionVetoed(IJobExecutionContext context, CancellationToken ct) => Job(context, "Job vetoed", LogLevel.Warning);
    public ValueTask TriggerMisfired(ITrigger trigger, IScheduler scheduler, CancellationToken ct)
    {
        alerts.Misfire(scheduler.SchedulerName, trigger.Key.Group, trigger.Key.Name, DateTimeOffset.UtcNow);
        return Notify(scheduler);
    }
    public ValueTask TriggerSkipped(ITrigger trigger, IScheduler scheduler, CancellationToken ct) => Notify(scheduler);
    public ValueTask TriggerRetriesExhausted(ITrigger trigger, IJobExecutionContext context, JobExecutionException jobException, CancellationToken ct) => Notify(context.Scheduler);
    public ValueTask TriggerFired(ITrigger trigger, IJobExecutionContext context, CancellationToken ct) => Notify(context.Scheduler);
    public ValueTask TriggerComplete(ITrigger trigger, IJobExecutionContext context, SchedulerInstruction instruction, CancellationToken ct) => Notify(context.Scheduler);
    private ValueTask Job(IJobExecutionContext context, string label, LogLevel level = LogLevel.Information)
    {
        var key = context.JobDetail.Key;
        journal.Write(context.Scheduler.SchedulerName, DashboardLogCategory.Execution, label, $"{key.Group} / {key.Name}", level);
        events.Notify(context.Scheduler.SchedulerName);
        return ValueTask.CompletedTask;
    }

    private ValueTask Notify(IScheduler scheduler, [System.Runtime.CompilerServices.CallerMemberName] string action = "")
    {
        if (action is not (nameof(TriggerFired) or nameof(TriggerComplete)))
        {
            var level = action switch
            {
                nameof(SchedulerError) or nameof(TriggerInError) or nameof(TriggersInError) or nameof(TriggerRetriesExhausted) => LogLevel.Error,
                nameof(TriggerSkipped) or nameof(TriggerMisfired) => LogLevel.Warning,
                _ => LogLevel.Information
            };
            var label = System.Text.Json.JsonNamingPolicy.SnakeCaseLower.ConvertName(action).Replace('_', ' ');
            journal.Write(scheduler.SchedulerName, DashboardLogCategory.Scheduler, char.ToUpperInvariant(label[0]) + label[1..], level: level);
        }
        events.Notify(scheduler.SchedulerName);
        return ValueTask.CompletedTask;
    }
}
