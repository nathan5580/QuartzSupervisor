using Quartz;

namespace QuartzSupervisor.Integration;

/// <summary>One projection of public trigger headers. Never include a job's parameters or execution diagnostics.</summary>
internal sealed class TriggerInventory
{
    private readonly Dictionary<JobKey, List<TriggerSummary>> _jobs = [];
    private readonly TriggerSummary[] _rows;
    private readonly IReadOnlyList<TriggerSummary> _upcoming;
    private readonly int _late;

    private TriggerInventory(IReadOnlyList<TriggerHeader> headers, DateTimeOffset now, bool index)
    {
        Count = headers.Count;
        _rows = index ? new TriggerSummary[Count] : [];
        var earliest = new List<TriggerHeader>(6);
        var cutoff = now.AddMinutes(-1);
        for (int i = 0; i < headers.Count; i++)
        {
            var header = headers[i];
            if (index)
            {
                var summary = _rows[i] = DashboardBackend.Summary(header);
                if (!_jobs.TryGetValue(header.JobKey, out var group)) _jobs[header.JobKey] = group = [];
                group.Add(summary);
            }
            if (header.State is TriggerState.Normal or TriggerState.Blocked && header.NextFireTimeUtc < cutoff) _late++;
            if (header.NextFireTimeUtc is null || header.State is not (TriggerState.Normal or TriggerState.Executing or TriggerState.Blocked)) continue;
            // Quartz returns keys in ordinal order. Equal times retain that order.
            int pos = earliest.Count;
            while (pos > 0 && earliest[pos - 1].NextFireTimeUtc > header.NextFireTimeUtc) pos--;
            if (pos >= 5) continue;
            earliest.Insert(pos, header);
            if (earliest.Count > 5) earliest.RemoveAt(5);
        }
        _upcoming = Array.AsReadOnly(earliest.Select(DashboardBackend.Summary).ToArray());
    }

    private int? jobCount;
    internal int Count { get; }
    internal DashboardOverview Overview(SchedulerSummary scheduler) => new(scheduler, jobCount!.Value, Count, _upcoming) { LateTriggers = _late };

    // Called only under the slot gate, or on a private transient projection.
    internal async Task CountJobsAsync(IScheduler scheduler, CancellationToken ct)
    {
        if (jobCount is not null) return;
        var page = await scheduler.QueryJobs(new JobQuery { Take = 0, IncludeTotalCount = true }, ct).ConfigureAwait(false);
        jobCount = page.TotalCount ?? 0;
    }

    internal IReadOnlyList<TriggerSummary> ForJob(JobKey job) => _jobs.TryGetValue(job, out var group) ? group : [];

    internal DashboardPage<TriggerSummary> Page(int skip, int take)
    {
        int start = Math.Min(Count, skip);
        int end = start + Math.Min(Count - start, take);
        return new(_rows[start..end], end < Count, skip, take);
    }

    internal static async Task<TriggerInventory> ReadAsync(IScheduler scheduler, bool overview, bool retain, CancellationToken ct)
    {
        var headers = await scheduler.QueryTriggers(new TriggerQuery { Take = PagedQuery.All }, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var inventory = new TriggerInventory(headers.Items, DateTimeOffset.UtcNow, !overview || (retain && TriggerInventoryCache.CanRetain(headers.Items.Count)));
        if (overview) await inventory.CountJobsAsync(scheduler, ct).ConfigureAwait(false);
        return inventory;
    }
}

/// <summary>Coalesce concurrent readers only after authorization, within one host and one local scheduler instance.</summary>
internal sealed class TriggerInventoryCache
{
    private const int Capacity = 100000;
    internal static bool CanRetain(int count) => count is >= 500 and <= Capacity;
    private sealed class Slot(IScheduler owner)
    {
        internal readonly IScheduler Owner = owner;
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal TriggerInventory? Value;
        internal long Until;
        internal int Generation;
    }
    private readonly object _gate = new();
    private readonly Dictionary<string, Slot> _slots = new(StringComparer.Ordinal);

    internal void Invalidate(string name)
    {
        lock (_gate)
        {
            if (!_slots.TryGetValue(name, out var slot)) return;
            slot.Generation++;
            slot.Value = null;
        }
    }

    private Slot GetSlot(IScheduler scheduler)
    {
        lock (_gate)
        {
            var name = scheduler.SchedulerName;
            if (_slots.TryGetValue(name, out var current) && ReferenceEquals(current.Owner, scheduler)) return current;
            if (_slots.Count >= 64) _slots.Remove(_slots.MinBy(item => item.Value.Until).Key);
            return _slots[name] = new(scheduler);
        }
    }

    internal TriggerInventory? Current(IScheduler scheduler)
    {
        lock (_gate)
        {
            return _slots.TryGetValue(scheduler.SchedulerName, out var slot) && ReferenceEquals(slot.Owner, scheduler)
                && slot.Until > Environment.TickCount64 ? slot.Value : null;
        }
    }

    internal async Task<TriggerInventory> ReadAsync(IScheduler scheduler, TimeSpan duration, bool overview, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (duration <= TimeSpan.Zero) return await TriggerInventory.ReadAsync(scheduler, overview, false, ct).ConfigureAwait(false);
        var slot = GetSlot(scheduler);
        await slot.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            int version;
            TriggerInventory? cached;
            lock (_gate)
            {
                if (slot.Until <= Environment.TickCount64) slot.Value = null;
                cached = slot.Value;
                version = slot.Generation;
            }
            if (cached is not null)
            {
                if (overview) await cached.CountJobsAsync(scheduler, ct).ConfigureAwait(false);
                return cached;
            }
            var value = await TriggerInventory.ReadAsync(scheduler, overview, true, ct).ConfigureAwait(false);
            if (!CanRetain(value.Count)) return value;
            lock (_gate)
            {
                if (version != slot.Generation || !_slots.TryGetValue(scheduler.SchedulerName, out var owner) || owner != slot) return value;
                var now = Environment.TickCount64;
                foreach (var old in _slots.Values)
                    if (old.Until <= now) old.Value = null;
                while (_slots.Values.Sum(s => s.Value?.Count ?? 0) + value.Count > Capacity)
                    _slots.Values.Where(s => s.Value is not null).MinBy(s => s.Until)!.Value = null;
                slot.Value = value;
                slot.Until = now + (long)duration.TotalMilliseconds;
            }
            return value;
        }
        finally { slot.Gate.Release(); }
    }
}
