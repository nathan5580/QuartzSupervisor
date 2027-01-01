using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace QuartzSupervisor.Integration;

public enum RecordKind { Execution, Alert, Audit, Connection, Log }

/// <summary>Operational facts only. Secrets, parameters, stack traces and execution log bodies are never persisted here.</summary>
public sealed record SupervisorRecord(string Id, string Scheduler, RecordKind Kind, DateTimeOffset TimestampUtc,
    string EventName, string? Target = null, string? Actor = null, DashboardExecution? Execution = null,
    SupervisorAlert? Alert = null);

public sealed record ArchiveQuery(string Scheduler, RecordKind Kind, DateTimeOffset FromUtc, DateTimeOffset ToUtc, int Take = 200);

/// <summary>Storage adapters must scope reads to the exact scheduler and kind, order newest first and ignore repeated IDs.</summary>
public interface ISupervisorStore
{
    Task InitializeAsync(CancellationToken ct);
    Task AppendAsync(IReadOnlyList<SupervisorRecord> records, CancellationToken ct);
    Task<IReadOnlyList<SupervisorRecord>> ReadAsync(ArchiveQuery query, CancellationToken ct);
    Task PruneAsync(DateTimeOffset olderThanUtc, CancellationToken ct);
}

public sealed class ArchiveOptions
{
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(30);
    public bool Executions { get; set; } = true;
    public bool Audit { get; set; } = true;
    public bool Alerts { get; set; } = true;
    public bool Connections { get; set; } = true;
    public bool Logs { get; set; }
    public bool IncludeActors { get; set; }
    public bool IncludeTargets { get; set; } = true;
    public int QueueCapacity { get; set; } = 4096;
}

internal sealed class SupervisorRecorder(IOptions<SchedulerDashboardOptions> options, ILogger<SupervisorRecorder> logger,
    ISupervisorStore? store = null) : BackgroundService
{
    private readonly ArchiveOptions _config = options.Value.Archive;
    private readonly Channel<SupervisorRecord>? _pending = store is null ? null :
        Channel.CreateBounded<SupervisorRecord>(new BoundedChannelOptions(options.Value.Archive.QueueCapacity) { SingleReader = true });
    private readonly SemaphoreSlim _setupGate = new(1, 1);
    private volatile bool _initialized;
    private long _lost;
    internal bool Enabled => store is not null;
    internal bool CaptureRuns => Enabled && _config.Executions;
    internal long Lost => Interlocked.Read(ref _lost);

    private void Add(SupervisorRecord entry)
    {
        if (_pending is null || _pending.Writer.TryWrite(entry)) return;
        if (options.Value.Telemetry) SupervisorTelemetry.ArchiveDrops.Add(1);
        if (Interlocked.Increment(ref _lost) % 100 == 1) logger.LogWarning("Quartz archive queue full. {Dropped} entries dropped.", Lost);
    }

    internal void Connection(string scheduler, string status)
    {
        if (Enabled && _config.Connections) Add(new(Guid.NewGuid().ToString("N"), scheduler, RecordKind.Connection, DateTimeOffset.UtcNow, status));
    }

    internal void Execution(DashboardExecution run)
    {
        if (!CaptureRuns || run.CompletedUtc is null || run.StartedUtc < DateTimeOffset.UtcNow - _config.Retention) return;
        var safe = run with { ErrorMessage = null, ProgressMessage = null, Log = null };
        Add(new(safe.Id, safe.SchedulerName, RecordKind.Execution, safe.StartedUtc, safe.Status,
            _config.IncludeTargets ? safe.JobGroup + " / " + safe.JobName : null, Execution: _config.IncludeTargets ? safe : null));
    }

    internal void Audit(DashboardAuditEntry audit)
    {
        if (!Enabled || !_config.Audit) return;
        Add(new(audit.Id, audit.SchedulerName, RecordKind.Audit, audit.TimestampUtc,
            audit.Action + " " + CommandOutcome.AuditStatus(audit), _config.IncludeTargets ? audit.Target : null,
            _config.IncludeActors ? audit.Actor : null));
    }

    internal void Log(string scheduler, DashboardLogEntry entry)
    {
        if (Enabled && _config.Logs) Add(new(Guid.NewGuid().ToString("N"), scheduler, RecordKind.Log, entry.TimestampUtc,
            entry.EventName, _config.IncludeTargets ? entry.Target : null));
    }

    internal void Alert(SupervisorAlert alert)
    {
        if (!Enabled || !_config.Alerts) return;
        var safe = _config.IncludeTargets ? alert : alert with { Target = null, Resource = null };
        Add(new(safe.Id + (safe.Active ? "-open" : "-closed"), safe.Scheduler, RecordKind.Alert, safe.ResolvedUtc ?? safe.OpenedUtc,
            safe.Kind + (safe.Active ? " opened" : " resolved"), safe.Target, Alert: safe));
    }

    // A request can reach the archive before BackgroundService has started.
    // Only successful setup is shared. A cancelled or failed attempt remains retryable.
    private async Task EnsureInitializedAsync(CancellationToken ct)
    {
        if (_initialized || store is null) return;
        await _setupGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_initialized) return;
            await store.InitializeAsync(ct).ConfigureAwait(false);
            _initialized = true;
        }
        finally { _setupGate.Release(); }
    }

    internal async Task<IReadOnlyList<SupervisorRecord>> ReadAsync(ArchiveQuery query, CancellationToken ct)
    {
        if (store is null) return [];
        if (string.IsNullOrWhiteSpace(query.Scheduler) || !Enum.IsDefined(query.Kind) || query.FromUtc > query.ToUtc || query.Take is < 1 or > 10000)
            throw new ArgumentException("Choose a scheduler, record kind, time window and 1 to 10,000 rows.");
        var allowed = query.Kind switch
        {
            RecordKind.Execution => _config.Executions,
            RecordKind.Audit => _config.Audit,
            RecordKind.Connection => _config.Connections,
            RecordKind.Alert => _config.Alerts,
            RecordKind.Log => _config.Logs,
            _ => false
        };
        if (!allowed) return [];
        var minimum = DateTimeOffset.UtcNow - _config.Retention;
        if (minimum > query.ToUtc) return [];
        if (query.FromUtc < minimum) query = query with { FromUtc = minimum };
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        var entries = await store.ReadAsync(query, ct).ConfigureAwait(false);
        return entries.Where(e => e.Scheduler == query.Scheduler && e.Kind == query.Kind && e.TimestampUtc >= query.FromUtc
                && e.TimestampUtc <= query.ToUtc && (e.Execution is null || e.Execution.SchedulerName == query.Scheduler)
                && (e.Alert is null || e.Alert.Scheduler == query.Scheduler))
            .Select(e => e with
            {
                Target = _config.IncludeTargets ? e.Target : null,
                Actor = _config.IncludeActors ? e.Actor : null,
                Execution = _config.IncludeTargets && e.Execution is { } run ? run with { ErrorMessage = null, ProgressMessage = null, Log = null } : null,
                Alert = !_config.IncludeTargets && e.Alert is { } alert ? alert with { Target = null, Resource = null } : e.Alert
            }).Take(query.Take).ToArray();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (store is null || _pending is null) return;
        var batch = new List<SupervisorRecord>(100);
        var nextPrune = DateTimeOffset.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await EnsureInitializedAsync(stoppingToken).ConfigureAwait(false);
                if (DateTimeOffset.UtcNow >= nextPrune)
                {
                    await store.PruneAsync(DateTimeOffset.UtcNow - _config.Retention, stoppingToken).ConfigureAwait(false);
                    nextPrune = DateTimeOffset.UtcNow.AddHours(1);
                }
                if (batch.Count == 0)
                {
                    using var tick = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    tick.CancelAfter(TimeSpan.FromMinutes(10));
                    try
                    {
                        if (!await _pending.Reader.WaitToReadAsync(tick.Token).ConfigureAwait(false)) break;
                    }
                    catch (OperationCanceledException) when (tick.IsCancellationRequested) { continue; }
                    while (batch.Count < 100 && _pending.Reader.TryRead(out var entry)) batch.Add(entry);
                }
                await store.AppendAsync(batch.ToArray(), stoppingToken).ConfigureAwait(false);
                batch.Clear();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogWarning("Quartz archive temporarily unavailable ({ErrorType}). Retrying in five seconds.", ex.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ConfigureAwait(false);
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_pending is not null)
        {
            _pending.Writer.TryComplete();
            if (ExecuteTask is { } worker)
            {
                try { await worker.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false); }
                catch (TimeoutException) { logger.LogWarning("Could not fully drain the Quartz archive backlog."); }
                catch (OperationCanceledException) { }
            }
        }
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }
}
