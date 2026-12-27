using QuartzSupervisor.Integration;

namespace QuartzSupervisor.Dashboard.Services;

/// <summary>Lightweight, per-circuit observations. Never hold raw logs or job parameters in chart state.</summary>
internal sealed record SourceRow(SchedulerSummary Scheduler, DashboardOverview? Overview, int Running, string? Error)
{
    internal string Status => Scheduler.Status == "Empty" ? "Empty" : Error is not null ? "Unavailable" : Overview?.Scheduler.Status ?? Scheduler.Status;
    internal DashboardExecution[] Runs { get; init; } = [];
    internal bool Partial { get; init; }
    internal DashboardExecution[] Archived { get; init; } = [];
    internal bool ArchiveTruncated { get; init; }
    internal bool ArchiveUnavailable { get; init; }
    internal bool HistoryAvailable { get; init; }
    internal int? Capacity { get; init; }
    internal DateTimeOffset Captured { get; init; }
    internal int Late => Status == "Running" ? Overview?.LateTriggers ?? 0 : 0;

    internal static async Task<SourceRow> LoadAsync(ISchedulerDashboardQueries queries, SchedulerSummary scheduler,
        DateTimeOffset start, DateTimeOffset end, int limit, bool details, CancellationToken token, int archiveLimit = 0, SourceRow? previous = null)
    {
        if (scheduler.Issue is not null || scheduler.IsEndpoint) return new(scheduler, null, 0, scheduler.Issue);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var ct = timeout.Token;
        try
        {
            var name = scheduler.Name;
            var overview = await queries.GetOverviewAsync(name, ct);
            var active = await queries.GetRunningAsync(name, ct);
            var row = new SourceRow(scheduler, overview, active.Count, null) { Captured = DateTimeOffset.UtcNow };
            // Only a failed status read takes a service offline. A history outage is independent.
            DashboardHistory? history = null;
            int? capacity = null;
            try
            {
                history = await queries.GetHistoryAsync(name, new() { FromUtc = start, ToUtc = end, Take = limit }, ct);
                if (details) capacity = (await queries.GetSchedulerDetailsAsync(name, ct)).MaxConcurrency;
            }
            catch (Exception ex) when (ex is not UnauthorizedAccessException && !token.IsCancellationRequested) { }
            if (archiveLimit > 0)
            {
                if (previous is { ArchiveUnavailable: false })
                    row = row with { Archived = previous.Archived, ArchiveTruncated = previous.ArchiveTruncated };
                else
                {
                    try
                    {
                        var records = await queries.GetArchiveAsync(new(name, RecordKind.Execution, start, end, archiveLimit), ct);
                        row = row with
                        {
                            Archived = records.Select(r => r.Execution).OfType<DashboardExecution>().ToArray(),
                            ArchiveTruncated = records.Count >= archiveLimit
                        };
                    }
                    catch (Exception ex) when (ex is not UnauthorizedAccessException && !token.IsCancellationRequested)
                    {
                        row = row with { ArchiveUnavailable = true };
                    }
                }
            }
            var completed = (history?.Page.Items ?? []).Concat(row.Archived).DistinctBy(r => r.Id).ToArray();
            var finished = completed.Where(r => !string.IsNullOrEmpty(r.FireInstanceId)).Select(r => (r.InstanceId, r.FireInstanceId)).ToHashSet();
            var runs = completed.Concat(active.Where(r => !finished.Contains((r.InstanceId, r.FireInstanceId))))
                .Where(r => r.StartedUtc >= start && r.StartedUtc <= end).DistinctBy(r => r.Id)
                .Select(r => r with { ErrorMessage = null, Log = null, ProgressMessage = null }).ToArray();
            return row with
            {
                Runs = runs,
                Partial = history?.Page.HasMore is true || row.ArchiveTruncated,
                HistoryAvailable = history?.Available is true,
                Capacity = capacity is > 0 ? capacity : null
            };
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            return new(scheduler, null, 0, "Could not read this scheduler. Check access and refresh.");
        }
    }
}

internal sealed record RunMetrics(int Count, int Succeeded, int Failed, int Running, double? Average, double? P50, double? P95, double? P99)
{
    internal int Other => Count - Succeeded - Failed - Running;
    internal double? Success => Succeeded + Failed == 0 ? null : 100d * Succeeded / (Succeeded + Failed);
    internal string SuccessLabel => Success is { } value ? value.ToString("0.##") + "%" : "—";

    internal static RunMetrics From(IEnumerable<DashboardExecution> executions)
    {
        int count = 0, succeeded = 0, failed = 0, running = 0;
        var times = new List<double>();
        foreach (var run in executions)
        {
            count++;
            if (run.CompletedUtc is not { } end) { running++; continue; }
            if (run.IsError) failed++;
            else if (run.Status is "Skipped" or "Cancelled") continue;
            else succeeded++;
            if (end >= run.StartedUtc) times.Add((end - run.StartedUtc).TotalMilliseconds);
        }
        times.Sort();
        double? At(double fraction) => times.Count == 0 ? null : times[(int)Math.Ceiling(times.Count * fraction) - 1];
        return new(count, succeeded, failed, running, times.Count == 0 ? null : times.Average(), At(.50), At(.95), At(.99));
    }

    internal static string Duration(double? ms) => ms is null ? "—" : DashboardTime.Duration(TimeSpan.FromMilliseconds(ms.Value));
}

internal sealed record RunInterval(DateTimeOffset Start, DateTimeOffset End, DashboardExecution[] Runs)
{
    internal RunMetrics Metrics { get; } = RunMetrics.From(Runs);
}

internal sealed class InsightData
{
    internal InsightData(IEnumerable<SourceRow> sources, DateTimeOffset start, DateTimeOffset end)
    {
        if (start >= end) throw new ArgumentOutOfRangeException(nameof(start));
        Start = start;
        End = end;
        Sources = sources.ToArray();
        Runs = Sources.SelectMany(s => s.Runs).Where(r => r.StartedUtc >= start && r.StartedUtc <= end)
            .DistinctBy(r => (r.SchedulerName, r.Id)).OrderByDescending(r => r.StartedUtc).ToArray();
        Metrics = RunMetrics.From(Runs);
    }

    internal DateTimeOffset Start { get; }
    internal DateTimeOffset End { get; }
    internal SourceRow[] Sources { get; }
    internal DashboardExecution[] Runs { get; }
    internal RunMetrics Metrics { get; }
    internal bool HasArchive => Sources.Any(r => r.Archived.Length != 0);
    internal bool ArchiveUnavailable => Sources.Any(r => r.ArchiveUnavailable);
    internal bool Partial => Sources.Any(r => r.Partial);
    internal bool HistoryMissing => Sources.Any(r => r.Overview is not null && !r.HistoryAvailable);

    internal RunInterval[] Intervals(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        long width = (End - Start).Ticks / count;
        if (width == 0) throw new ArgumentOutOfRangeException(nameof(count));
        var groups = Runs.ToLookup(r => (int)Math.Min(count - 1, (r.StartedUtc - Start).Ticks / width));
        return Enumerable.Range(0, count).Select(i => new RunInterval(
            Start.AddTicks(i * width), i == count - 1 ? End : Start.AddTicks((i + 1) * width), groups[i].ToArray())).ToArray();
    }
}
