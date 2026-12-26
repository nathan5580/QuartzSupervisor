using Quartz;
using QuartzSupervisor.Integration;

namespace QuartzSupervisor.Dashboard.Services;

/// <summary>Assign each observed run to one UTC bucket by its start. Percentiles use completed durations only.</summary>
internal sealed record ActivitySeries(DateTimeOffset Start, DateTimeOffset End, ActivityBucket[] Buckets,
    long Completed, long Failed, long Running, double? P95)
{
    internal long Other => Buckets.Sum(x => x.Other);
    internal long Total => Completed + Failed + Running + Other;
    internal bool UsesBucketPeak { get; init; }

    // Coarsen the same captured data on resize. Keep raw intervals equal and preserve
    // the two UTC-clipped edges of the scheduler's native statistics.
    internal ActivityBucket[] Fit(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        if (Buckets.Length <= capacity) return Buckets;
        int groupSize = 1 + (Buckets.Length - 1) / capacity;
        if (!UsesBucketPeak)
            while (Buckets.Length % groupSize != 0) groupSize++;

        return Buckets.Chunk(groupSize).Select(group => new ActivityBucket(group[0].Start, group[^1].End)
        {
            Completed = group.Sum(b => b.Completed),
            Failed = group.Sum(b => b.Failed),
            Running = group.Sum(b => b.Running),
            Other = group.Sum(b => b.Other),
            P95 = UsesBucketPeak ? group.Max(b => b.P95) : Percentile(group.SelectMany(b => b.Durations).ToList())
        }).ToArray();
    }

    internal static ActivitySeries FromStatistics(DateTimeOffset capture, int minutes, ExecutionStatistics statistics,
        IEnumerable<DashboardExecution> running)
    {
        var start = capture.AddMinutes(-minutes);
        var width = statistics.BucketSize;
        // Quartz aligns buckets on the UTC grid. Clip the two partial intervals for accurate drill-down.
        var origin = new DateTimeOffset(start.UtcTicks - start.UtcTicks % width.Ticks, TimeSpan.Zero);
        // At an exact boundary a run starting "now" belongs to the last visible
        // interval. Never emit a zero-duration link to the timeline.
        int count = 1 + (int)(((capture - origin).Ticks - 1) / width.Ticks);
        int Index(DateTimeOffset value) => Math.Min((int)((value - origin).Ticks / width.Ticks), count - 1);
        var buckets = Enumerable.Range(0, count).Select(i =>
        {
            var end = origin + (i + 1) * width;
            return new ActivityBucket(i == 0 ? start : end - width, end > capture ? capture : end);
        }).ToArray();
        foreach (var row in statistics.Buckets)
        {
            if (row.StartUtc < origin || row.StartUtc > capture) continue;
            var bucket = buckets[Index(row.StartUtc)];
            bucket.Completed += row.SucceededCount;
            bucket.Failed += row.FailedCount;
            bucket.Other += row.CancelledCount + row.SkippedCount;
            bucket.P95 = Math.Max(bucket.P95 ?? 0, row.P95Duration.TotalMilliseconds);
        }
        foreach (var run in running.DistinctBy(x => x.Id))
            if (run.StartedUtc >= start && run.StartedUtc <= capture && run.CompletedUtc is null)
                buckets[Index(run.StartedUtc)].Running++;
        // Bucket percentiles cannot be combined into an exact percentile for the full period.
        return new(start, capture, buckets, buckets.Sum(x => x.Completed), buckets.Sum(x => x.Failed),
            buckets.Sum(x => x.Running), buckets.Max(x => x.P95))
        { UsesBucketPeak = true };
    }

    internal static ActivitySeries Build(DateTimeOffset capture, int minutes, IEnumerable<DashboardExecution> history,
        IEnumerable<DashboardExecution> running)
    {
        var count = minutes switch { 5 => 30, 60 => 30, 1440 => 48, _ => throw new ArgumentOutOfRangeException(nameof(minutes)) };
        var span = TimeSpan.FromMinutes(minutes);
        var width = span / count;
        var start = capture - span;
        var buckets = Enumerable.Range(0, count).Select(i => new ActivityBucket(start + i * width, start + (i + 1) * width)).ToArray();
        var durations = new List<double>();
        foreach (var run in history.Concat(running).DistinctBy(x => x.Id))
        {
            if (run.StartedUtc < start || run.StartedUtc > capture) continue;
            var index = Math.Min((int)((run.StartedUtc - start).Ticks / width.Ticks), count - 1);
            var bucket = buckets[index];
            if (run.CompletedUtc is not { } end) { bucket.Running++; continue; }
            if (run.IsError) bucket.Failed++;
            else if (run.Status is "Skipped" or "Cancelled") bucket.Other++;
            else bucket.Completed++;
            if (end < run.StartedUtc) continue;
            var ms = (end - run.StartedUtc).TotalMilliseconds;
            bucket.Durations.Add(ms);
            durations.Add(ms);
        }
        foreach (var bucket in buckets) bucket.P95 = Percentile(bucket.Durations);
        return new(start, capture, buckets, buckets.Sum(x => x.Completed), buckets.Sum(x => x.Failed),
            buckets.Sum(x => x.Running), Percentile(durations));
    }

    private static double? Percentile(List<double> durations)
    {
        if (durations.Count == 0) return null;
        durations.Sort();
        return durations[(int)Math.Ceiling(durations.Count * .95) - 1];
    }
}

internal sealed class ActivityBucket(DateTimeOffset start, DateTimeOffset end)
{
    internal DateTimeOffset Start { get; } = start;
    internal DateTimeOffset End { get; } = end;
    internal long Completed { get; set; }
    internal long Failed { get; set; }
    internal long Running { get; set; }
    internal long Other { get; set; }
    internal long Count => Completed + Failed + Running + Other;
    internal List<double> Durations { get; } = [];
    internal double? P95 { get; set; }
}
