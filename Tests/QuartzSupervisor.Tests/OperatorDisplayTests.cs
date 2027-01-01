using QuartzSupervisor.Dashboard.Pages;
using QuartzSupervisor.Dashboard.Services;
using QuartzSupervisor.Integration;
using Xunit;

namespace QuartzSupervisor.Tests;

public sealed class OperatorDisplayTests
{
    [Fact]
    public void Chart_failures_and_fixed_24_hours_share_the_same_cutoff_and_distinct_windows()
    {
        var end = new DateTimeOffset(2027, 1, 1, 15, 0, 0, TimeSpan.Zero);
        DashboardExecution Run(string id, int minutes, bool error = true)
        {
            var start = end.AddMinutes(-minutes);
            return new(id, "shop/orders", "send", "billing", start, start, error);
        }
        DashboardExecution[] rows = [Run("future", -1), Run("now", 0), Run("ok", 1, false), Run("middle", 2),
            Run("start", 5), Run("yesterday", 1440), Run("older", 1441)];
        var history = new DashboardHistory(new(rows, false, 0, 50), true, "test", null);
        var day = Overview.FailuresWithin(history, end, 1440);
        var five = Overview.FailuresWithin(day, end, 5);
        Assert.Equal(4, day.Page.Items.Count);
        Assert.Equal(["now", "middle", "start"], five.Page.Items.Select(r => r.Id));
        Assert.Equal(ActivitySeries.Build(end, 5, rows, []).Failed, five.Page.Items.Count);
        Assert.False(Overview.FailuresWithin(history with { Available = false }, end, 5).Available);
    }

    [Theory]
    [InlineData(3, 28, "forward")]
    [InlineData(10, 31, "back")]
    public void Luxembourg_preview_uses_native_instants_across_missing_and_repeated_hours(int month, int day, string direction)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Luxembourg");
        var local = new DateTime(2027, month, day, 2, 30, 0, DateTimeKind.Unspecified);
        Assert.Equal(month == 3, zone.IsInvalidTime(local));
        Assert.Equal(month == 10, zone.IsAmbiguousTime(local));
        var start = new DateTimeOffset(2027, month, day - 1, 0, 0, 0, TimeSpan.Zero);
        var schedule = DashboardBackend.Build(new TriggerDefinition
        {
            Name = "daily",
            JobName = "sync",
            CronExpression = "0 30 2 * * ?",
            TimeZoneId = zone.Id,
            StartUtc = start
        });
        var times = DashboardBackend.Occurrences(schedule, null, start, start.AddDays(4), 10, CancellationToken.None);
        Assert.Contains(direction, Trigger.ClockChange(zone, times));
        Assert.Null(Trigger.ClockChange(TimeZoneInfo.Utc, times));
        Assert.All(times, instant =>
        {
            var projected = TimeZoneInfo.ConvertTime(instant, zone);
            Assert.False(zone.IsInvalidTime(projected.DateTime));
            Assert.Equal(instant.UtcDateTime, projected.UtcDateTime);
        });
        var calendar = DashboardBackend.Build(new CalendarDefinition
        {
            Name = "closure",
            Kind = "Holiday",
            TimeZoneId = zone.Id,
            ExcludedDates = [DateOnly.FromDateTime(local.AddDays(1))]
        });
        var restricted = DashboardBackend.Occurrences(schedule, calendar, start, start.AddDays(4), 10, CancellationToken.None);
        Assert.Equal(times.Where(x => TimeZoneInfo.ConvertTime(x, zone).Date != local.Date.AddDays(1)), restricted);
        Assert.True(restricted.Count < times.Count);
    }
}
