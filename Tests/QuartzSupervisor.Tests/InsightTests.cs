using QuartzSupervisor.Dashboard.Services;
using QuartzSupervisor.Integration;
using Xunit;

namespace QuartzSupervisor.Tests;

public sealed class InsightTests
{
    private static readonly DateTimeOffset _anchor = new(2026, 9, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Percentiles_use_raw_observations_and_exclude_running_cancelled_and_skipped_work()
    {
        var runs = Enumerable.Range(1, 100).Select(i => new DashboardExecution(i.ToString(), "stock", "sync", "data",
            _anchor, _anchor.AddMilliseconds(i), i % 4 == 0)).ToList();
        runs.Add(new("skip", "stock", "sync", "data", _anchor, _anchor.AddMinutes(2), false) { Status = "Skipped" });
        runs.Add(new("cancel", "stock", "sync", "data", _anchor, _anchor.AddMinutes(2), false) { Status = "Cancelled" });
        runs.Add(new("live", "stock", "sync", "data", _anchor, null, false));
        var result = RunMetrics.From(runs);
        Assert.Equal(75, result.Success);
        Assert.Equal(50.5, result.Average);
        Assert.Equal(50, result.P50);
        Assert.Equal(95, result.P95);
        Assert.Equal(99, result.P99);
        Assert.Equal(2, result.Other);
        Assert.Equal(1, result.Running);
        Assert.Null(RunMetrics.From([]).Success);
    }

    [Fact]
    public void Aliases_isolate_duplicate_fire_ids_and_bucket_edges_are_lossless()
    {
        SourceRow Source(string api) => new(new(api + "/main", "Running"), null, 0, null)
        {
            Runs = Enumerable.Range(-1, 63).Select(i => new DashboardExecution(i.ToString(), api + "/main",
                "sync", "data", _anchor.AddMinutes(i), _anchor.AddMinutes(i).AddSeconds(2), false)).ToArray()
        };
        var data = new InsightData([Source("east"), Source("west"), Source("east")], _anchor, _anchor.AddHours(1));
        Assert.Equal(122, data.Metrics.Succeeded);
        foreach (var size in new[] { 7, 24, 36 })
        {
            var slots = data.Intervals(size);
            Assert.Equal(_anchor, slots[0].Start);
            Assert.Equal(_anchor.AddHours(1), slots[^1].End);
            Assert.Equal(122, slots.Sum(s => s.Metrics.Count));
            Assert.True(slots.Zip(slots.Skip(1)).All(pair => pair.First.End == pair.Second.Start));
        }
    }
}
