using QuartzSupervisor.Dashboard.Services;
using QuartzSupervisor.Integration;
using Xunit;

namespace QuartzSupervisor.Tests;

public class ActivitySeriesTests
{
    private static readonly DateTimeOffset _now = new(2026, 12, 26, 13, 30, 0, TimeSpan.Zero);

    private static DashboardExecution Run(string id, int seconds, int? durationMs, bool failed = false)
    {
        var time = _now.AddSeconds(-seconds);
        return new(id, "orders", "sync", "billing", time,
            durationMs is null ? null : time.AddMilliseconds(durationMs.Value), failed);
    }

    [Fact]
    public void Bucket_edges_are_unique_and_live_durations_are_not_counted()
    {
        var chart = ActivitySeries.Build(_now, 5,
            [Run("expired", 301, 50), Run("start", 300, 10), Run("boundary", 290, 200, true), Run("same", 11, 0)],
            [Run("same", 11, null), Run("running", 0, null), Run("future", -1, null)]);
        Assert.Equal(4, chart.Total);
        Assert.Equal(2, chart.Completed);
        Assert.Equal(1, chart.Running);
        Assert.Equal(1, chart.Failed);
        Assert.Equal(1, chart.Buckets[0].Completed);
        Assert.Equal(1, chart.Buckets[1].Failed);
        Assert.Equal(1, chart.Buckets[^1].Running);
        Assert.Null(chart.Buckets[^1].P95);
        Assert.Equal(200, chart.P95);
    }

    [Fact]
    public void Narrow_charts_recompute_percentiles_from_all_durations_in_the_combined_interval()
    {
        // The slow outlier is in a separate full-size column. Averaging the two p95s,
        // or taking their maximum, would give an incorrect value on the phone.
        var runs = Enumerable.Range(1, 20).Select(i => Run(i.ToString(), 4, 25)).Append(Run("slow", 14, 2000, true));
        var chart = ActivitySeries.Build(_now, 5, runs, [Run("live", 26, null)]);
        var phone = chart.Fit(10);

        Assert.Equal(10, phone.Length);
        Assert.Equal(25, phone[^1].P95);
        Assert.Equal(2000, chart.Buckets[^2].P95);
        Assert.Equal(20, phone[^1].Completed);
        Assert.Equal(1, phone[^1].Failed);
        Assert.Equal(1, phone[^1].Running);
        Assert.Equal(chart.Total, phone.Sum(b => b.Count));
        Assert.Equal(chart.Start, phone[0].Start);
        Assert.Equal(chart.End, phone[^1].End);
        Assert.All(phone, b => Assert.Equal(TimeSpan.FromSeconds(30), b.End - b.Start));
        Assert.Same(chart.Buckets, chart.Fit(40));
    }

    [Theory]
    [InlineData(5, 30)]
    [InlineData(60, 30)]
    [InlineData(1440, 48)]
    public void P95_uses_nearest_rank_for_completed_runs(int minutes, int buckets)
    {
        var chart = ActivitySeries.Build(_now, minutes, Enumerable.Range(1, 100).Select(i => Run(i.ToString(), 1, i)), []);
        Assert.Equal(buckets, chart.Buckets.Length);
        Assert.Equal(95, chart.P95);
        Assert.Equal(95, chart.Buckets[^1].P95);
        Assert.Equal(_now, chart.Buckets[^1].End);
        Assert.Equal(_now.AddMinutes(-minutes), chart.Start);
        foreach (var capacity in new[] { 1, 6, 9, 10, 15, 20, 32, 48 })
        {
            var fit = chart.Fit(capacity);
            Assert.InRange(fit.Length, 1, capacity);
            Assert.Equal(chart.Total, fit.Sum(b => b.Count));
            Assert.Equal(chart.Start, fit[0].Start);
            Assert.Equal(chart.End, fit[^1].End);
            Assert.Equal(fit.Skip(1).Select(b => b.Start), fit.SkipLast(1).Select(b => b.End));
        }
    }
}
