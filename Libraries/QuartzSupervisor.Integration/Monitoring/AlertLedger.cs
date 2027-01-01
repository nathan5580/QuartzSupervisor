using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace QuartzSupervisor.Integration;

internal sealed record Observation(string Scheduler, string Status, IReadOnlyList<DashboardExecution> Finished,
    IReadOnlyList<DashboardExecution> Running, int? Capacity, bool HistoryAvailable, bool Truncated = false);

internal sealed record AlertSnapshot(IReadOnlyList<SupervisorAlert> Items, bool Partial, DateTimeOffset? ObservedUtc);

/// <summary>Open each incident once. Maintain the local record even when notification delivery is paused.</summary>
internal sealed class AlertLedger(IOptions<SchedulerDashboardOptions> options, SupervisorRecorder recorder, ILogger<AlertLedger> logger)
{
    private readonly AlertOptions _rules = options.Value.Alerts;
    private readonly object _gate = new();
    private readonly Dictionary<string, (DateTimeOffset At, bool Partial)> _coverage = new(StringComparer.Ordinal);
    private readonly Dictionary<Key, SupervisorAlert> _active = [];
    private readonly Queue<SupervisorAlert> _resolved = new();
    private readonly Dictionary<Key, DateTimeOffset> _lastSent = [];
    private readonly HashSet<string> _announced = [];
    private readonly Dictionary<string, DateTimeOffset> _saturated = new(StringComparer.Ordinal);
    private readonly Dictionary<ExpectedJob, DateTimeOffset> _observing = [];
    private readonly Dictionary<Key, DateTimeOffset> _misfired = [];
    private readonly record struct Key(string Scheduler, AlertKind Kind, string? Group = null, string? Target = null);
    internal Channel<SupervisorAlert> Notifications { get; } = Channel.CreateBounded<SupervisorAlert>(256);

    internal IReadOnlyList<SupervisorAlert> Read(string scheduler) => Snapshot(scheduler).Items;

    internal AlertSnapshot Snapshot(string scheduler)
    {
        lock (_gate)
        {
            var rows = _active.Values.Where(a => a.Scheduler == scheduler).OrderByDescending(a => a.OpenedUtc)
                .Concat(_resolved.Reverse().Where(a => a.Scheduler == scheduler)).Take(501).ToArray();
            var known = _coverage.TryGetValue(scheduler, out var sample);
            var stale = !known || DateTimeOffset.UtcNow - sample.At > _rules.Interval * 2 + TimeSpan.FromSeconds(10);
            return new(rows.Take(500).ToArray(), stale || sample.Partial || rows.Length > 500, known ? sample.At : null);
        }
    }

    internal void Misfire(string scheduler, string group, string trigger, DateTimeOffset now)
    {
        if (!_rules.Enabled || !_rules.Misfires) return;
        lock (_gate)
        {
            var key = new Key(scheduler, AlertKind.Misfire, group, trigger);
            if (_misfired.Count >= 2000 && !_misfired.ContainsKey(key)) return;
            _misfired[key] = now;
            Set(key, true, "Trigger missed its scheduled time.", now);
        }
    }

    internal void Availability(string scheduler, bool online, DateTimeOffset now)
    {
        if (!_rules.Enabled) return;
        lock (_gate)
        {
            if (!online) _coverage.Remove(scheduler);
            if (_rules.Offline) Set(new(scheduler, AlertKind.Offline), !online, "The scheduler could not be reached.", now);
        }
    }

    internal void Observe(Observation sample, DateTimeOffset now)
    {
        if (!_rules.Enabled) return;
        var scheduler = sample.Scheduler;
        // An older page is harmless if the returned starts already span the rule's window.
        var oldest = sample.Truncated && sample.Finished.Count > 0 ? sample.Finished.Min(r => r.StartedUtc) : now;
        var incompleteWindow = sample.Truncated && oldest >= now - _rules.Window;
        var observed = sample.Finished.Where(r => r.CompletedUtc >= now - _rules.Window && r.Status is not ("Cancelled" or "Skipped"))
            .OrderByDescending(r => r.CompletedUtc).ToArray();
        lock (_gate)
        {
            Availability(scheduler, true, now);
            if (_coverage.Count >= 10000 && !_coverage.ContainsKey(scheduler)) _coverage.Remove(_coverage.Keys.First());
            _coverage[scheduler] = (now, !sample.HistoryAvailable || incompleteWindow ||
                (sample.Truncated && _rules.Expected.Any(w => w.Scheduler == scheduler && oldest >= now - w.MaximumSilence)));
            if (_rules.Standby)
                Set(new(scheduler, AlertKind.Standby), sample.Status == "Standby", "Scheduling is paused.", now);

            if (_rules.Saturation is { } delay && sample.Capacity is > 0)
            {
                if (sample.Running.Count >= sample.Capacity) _saturated.TryAdd(scheduler, now);
                else _saturated.Remove(scheduler);
                Set(new(scheduler, AlertKind.Capacity), _saturated.TryGetValue(scheduler, out var from) && now - from >= delay,
                    "The connected node is at capacity.", now);
            }

            var durationKeys = new HashSet<Key>();
            if (_rules.MaxDuration is { } limit)
            {
                foreach (var run in sample.Running.Where(r => now - r.StartedUtc > limit))
                {
                    var key = new Key(scheduler, AlertKind.Duration, run.JobGroup, run.JobName);
                    durationKeys.Add(key);
                    Set(key, true, "An execution is over the configured duration.", now);
                }
                foreach (var key in _active.Keys.Where(k => k.Scheduler == scheduler && k.Kind == AlertKind.Duration && !durationKeys.Contains(k)).ToArray())
                    Set(key, false, "", now);
            }

            foreach (var item in _misfired.Where(x => x.Key.Scheduler == scheduler && now - x.Value >= _rules.Window).ToArray())
            {
                _misfired.Remove(item.Key);
                Set(item.Key, false, "", now);
            }

            foreach (var key in _active.Keys.Where(k => k.Scheduler == scheduler).ToArray())
                Announce(key, _active[key], now);

            if (!sample.HistoryAvailable) return;
            // History is ordered by start, not by completion. A missing page can change both a
            // rate and a failure streak. Do not recover these rules without sufficient evidence.
            if (!incompleteWindow && _rules.ErrorRatePercent is { } percent)
            {
                var rate = observed.Length == 0 ? 0 : 100d * observed.Count(r => r.IsError) / observed.Length;
                if (observed.Length >= _rules.MinimumRuns)
                    Set(new(scheduler, AlertKind.ErrorRate), rate >= percent,
                        $"The execution error rate reached {rate:0.#}%.", now);
            }
            foreach (var watch in _rules.Expected.Where(w => w.Scheduler == scheduler))
            {
                _observing.TryAdd(watch, now);
                var latest = sample.Finished.Concat(sample.Running).Where(r => r.JobName == watch.Job && r.JobGroup == watch.Group)
                    .Select(r => (DateTimeOffset?)r.StartedUtc).Max();
                if (latest is { } seen && seen > _observing[watch]) _observing[watch] = seen;
                var missing = now - _observing[watch] > watch.MaximumSilence;
                if (sample.Truncated && missing && oldest >= now - watch.MaximumSilence) continue;
                Set(new(scheduler, AlertKind.Missing, watch.Group, watch.Job), missing,
                    "No execution observed within the expected interval.", now);
            }

            if (incompleteWindow) return;
            foreach (var group in observed.GroupBy(r => (r.JobGroup, r.JobName)))
            {
                var (g, name) = group.Key;
                if (_rules.ConsecutiveFailures > 0)
                {
                    var streak = group.TakeWhile(r => r.IsError).Count();
                    var key = new Key(scheduler, AlertKind.Failures, g, name);
                    if (streak >= _rules.ConsecutiveFailures || !group.First().IsError)
                        Set(key, streak >= _rules.ConsecutiveFailures, $"{streak} consecutive failures observed.", now);
                }
                if (_rules.DurationMultiplier is { } multiplier)
                {
                    var prior = group.Skip(1).Where(r => !r.IsError).Take(20).Select(Duration).Order().ToArray();
                    if (prior.Length >= 5)
                        Set(new(scheduler, AlertKind.Slow, g, name), Duration(group.First()) > Math.Max(1, prior[(prior.Length - 1) / 2]) * multiplier,
                            "The latest run exceeded its usual duration.", now);
                }
            }
        }
        static double Duration(DashboardExecution run) => (run.CompletedUtc!.Value - run.StartedUtc).TotalMilliseconds;
    }

    private void Set(Key key, bool active, string summary, DateTimeOffset now)
    {
        if (active)
        {
            if (!_active.TryGetValue(key, out var alert))
            {
                if (_active.Count >= 2000) return;
                var target = _rules.IncludeTargetNames && key.Target is not null ? key.Group + " / " + key.Target : null;
                alert = new(Guid.NewGuid().ToString("N"), key.Scheduler, key.Kind, target, summary, now)
                {
                    Resource = target is not null && key.Group is not null && key.Target is not null ? new(key.Group, key.Target) : null
                };
                _active[key] = alert;
                recorder.Alert(alert);
                if (options.Value.Telemetry) SupervisorTelemetry.Incidents.Add(1, new KeyValuePair<string, object?>("kind", alert.Kind.ToString()));
            }
            Announce(key, alert, now);
        }
        else if (_active.Remove(key, out var previous))
        {
            var resolved = previous with { ResolvedUtc = now };
            _resolved.Enqueue(resolved);
            while (_resolved.Count > 500) _resolved.Dequeue();
            recorder.Alert(resolved);
            if (_announced.Remove(previous.Id) && _rules.Recovery && !_rules.IsQuiet(now)) Queue(resolved);
        }
    }

    private void Announce(Key key, SupervisorAlert alert, DateTimeOffset now)
    {
        if (_announced.Contains(alert.Id) || _rules.IsQuiet(now)) return;
        if (_lastSent.TryGetValue(key, out var at) && now - at < _rules.Cooldown) return;
        if (_lastSent.Count >= 4096) _lastSent.Remove(_lastSent.MinBy(p => p.Value).Key);
        if (!Queue(alert)) return;
        _lastSent[key] = now;
        _announced.Add(alert.Id);
    }

    private bool Queue(SupervisorAlert alert)
    {
        if (Notifications.Writer.TryWrite(alert)) return true;
        if (options.Value.Telemetry) SupervisorTelemetry.NotificationOverflows.Add(1);
        logger.LogWarning("Notification queue full for alert {AlertId}", alert.Id);
        return false;
    }
}

internal sealed class AlertDelivery(AlertLedger ledger, IOptions<SchedulerDashboardOptions> options,
    IEnumerable<IAlertDestination> services, ILogger<AlertDelivery> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Alerts.Enabled) return;
        var destinations = options.Value.Alerts.Destinations.Concat(services).ToArray();
        await foreach (var alert in ledger.Notifications.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
        {
            logger.Log(alert.Active ? LogLevel.Warning : LogLevel.Information, "Quartz incident {AlertId} {State} {Kind} on {Scheduler} {Target}",
                alert.Id, alert.Active ? "opened" : "resolved", alert.Kind, alert.Scheduler, alert.Target);
            foreach (var destination in destinations)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                try { await destination.SendAsync(alert, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false); }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    if (options.Value.Telemetry)
                    {
                        var channel = destination switch { AlertWebhook hook => hook.Channel, AlertEmail => "smtp", _ => "custom" };
                        SupervisorTelemetry.DeliveryFailures.Add(1, new KeyValuePair<string, object?>("channel", channel));
                    }
                    logger.LogWarning("Delivery of {AlertId} to {Destination} failed ({ErrorType})", alert.Id, destination.GetType().Name, ex.GetType().Name);
                }
            }
        }
    }
}
