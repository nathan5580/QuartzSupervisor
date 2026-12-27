using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace QuartzSupervisor.Integration;

/// <summary>Bounded, process-local operational events. Security audit records are managed separately.</summary>
public sealed class DashboardLogOptions
{
    public bool Enabled { get; set; } = true;
    public int Capacity { get; set; } = 1000;
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(1);
    public LogLevel MinimumLevel { get; set; } = LogLevel.Information;
    public bool Executions { get; set; } = true;
    public bool Commands { get; set; } = true;
    public bool Connections { get; set; } = true;
    public bool SchedulerEvents { get; set; } = true;
    public bool IncludeTargetNames { get; set; } = true;
    public bool WriteToLogger { get; set; }
}

public enum DashboardLogCategory { Execution, Command, Connection, Scheduler }

public sealed record DashboardLogEntry(long Id, DateTimeOffset TimestampUtc, LogLevel Level, DashboardLogCategory Category,
    string EventName, string? Target);

internal sealed class DashboardJournal(IOptions<SchedulerDashboardOptions> options, ILogger<DashboardJournal> logger, SupervisorRecorder recorder)
{
    private readonly Queue<(string Scheduler, DashboardLogEntry Entry)> _entries = new();
    private readonly DashboardLogOptions _config = options.Value.Logs;
    private long _nextId;

    private bool Accepts(DashboardLogCategory category, LogLevel level) => _config.Enabled && level >= _config.MinimumLevel
        && category switch
        {
            DashboardLogCategory.Execution => _config.Executions,
            DashboardLogCategory.Command => _config.Commands,
            DashboardLogCategory.Connection => _config.Connections,
            DashboardLogCategory.Scheduler => _config.SchedulerEvents,
            _ => false
        };

    // Event names are fixed by the integration. No raw SSE payload, data map, exception or user identity.
    internal void Write(string scheduler, DashboardLogCategory category, string eventName, string? target = null,
        LogLevel level = LogLevel.Information)
    {
        if (!Accepts(category, level)) return;
        var name = target is null || !_config.IncludeTargetNames ? null : Clean(target);
        lock (_entries)
        {
            var now = DateTimeOffset.UtcNow;
            var entry = new DashboardLogEntry(++_nextId, now, level, category, eventName, name);
            _entries.Enqueue((scheduler, entry));
            recorder.Log(scheduler, entry);
            Trim(now);
        }
        if (_config.WriteToLogger)
            logger.Log(level, "Quartz {Scheduler} {Category} {EventName} {Target}", Clean(scheduler), category, eventName, name);
    }

    internal IReadOnlyList<DashboardLogEntry> Read(string scheduler)
    {
        lock (_entries)
        {
            Trim(DateTimeOffset.UtcNow);
            return _entries.Where(e => e.Scheduler == scheduler).Reverse().Select(e => e.Entry).ToArray();
        }
    }

    // Remote histories already retain completed runs. Project them on demand, without copying remote diagnostics
    // into the host buffer or duplicating events when multiple operators view the same scheduler.
    internal IReadOnlyList<DashboardLogEntry> WithHistory(string scheduler, DashboardHistory history)
    {
        var entries = Read(scheduler).ToList();
        var now = DateTimeOffset.UtcNow;
        long id = 0;
        foreach (var run in history.Page.Items)
        {
            if (run.CompletedUtc is not { } end || now - end > _config.Retention) continue;
            var level = run.IsError ? LogLevel.Error : run.Status == "Cancelled" ? LogLevel.Warning : LogLevel.Information;
            if (!Accepts(DashboardLogCategory.Execution, level)) continue;
            entries.Add(new(--id, end, level, DashboardLogCategory.Execution, $"Job {run.Status.ToLowerInvariant()}",
                _config.IncludeTargetNames ? Clean($"{run.JobGroup} / {run.JobName}") : null));
        }
        return entries.OrderByDescending(e => e.TimestampUtc).Take(_config.Capacity).ToArray();
    }

    private void Trim(DateTimeOffset now)
    {
        while (_entries.TryPeek(out var oldest) && (_entries.Count > _config.Capacity || now - oldest.Entry.TimestampUtc > _config.Retention))
            _entries.Dequeue();
    }

    private static string Clean(string value) => new(value.Take(512).Where(c => !char.IsControl(c)).ToArray());
}
