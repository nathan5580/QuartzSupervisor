using Quartz;
using QuartzSupervisor.Dashboard.Services;
using Xunit;

namespace QuartzSupervisor.Tests;

public sealed class CronPatternTests
{
    [Theory]
    [InlineData("0/15 * * * * ?")]
    [InlineData("0 0/7 * * * ?")]
    [InlineData("0 0 0/1 * * ?")]
    [InlineData("0 45 0/3 * * ?")]
    [InlineData("0 0 9 * * ?")]
    [InlineData("0 10 8 ? * MON-FRI")]
    [InlineData("0 59 23 ? * MON,WED,SUN")]
    [InlineData("0 15 0 31 * ?")]
    [InlineData("0 15 12 1W * ?")]
    [InlineData("0 0 8 LW * ?")]
    [InlineData("0 10 19 L * ?")]
    public void Presets_round_trip_through_native_quartz(string text)
    {
        var pattern = CronPattern.Read(text);
        Assert.NotEqual(CronMode.Advanced, pattern.Mode);
        Assert.Equal(text, pattern.Build());
        Assert.True(CronExpression.TryParse(pattern.Build(), out _));
        Assert.NotNull(CronPattern.Next(text, TimeZoneInfo.Utc, DateTimeOffset.UtcNow));
    }

    [Theory]
    [InlineData("1 2 3 ? * MON#1 2030")]
    [InlineData("0 0 10 1,3 * FRI")]
    [InlineData("0 0 0 1 * ? 2099")]
    [InlineData("not a cron")]
    [InlineData("0 0 12 ? * THU#4")]
    [InlineData("0 0 0 31/2 * ?")]
    public void Unsupported_patterns_never_fall_back_to_a_different_schedule(string text) =>
        Assert.Equal(CronMode.Advanced, CronPattern.Read(text).Mode);

    [Fact]
    public void Luxembourg_weekdays_keep_local_time_across_spring_and_autumn()
    {
        var zone = CronPattern.Zone("Europe/Luxembourg")!;
        var pattern = new CronPattern(CronMode.Weekdays, Hour: 8, Minute: 30).Build();
        foreach (var date in new[] { new DateTimeOffset(2027, 3, 26, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2027, 10, 29, 0, 0, 0, TimeSpan.Zero) })
        {
            var friday = CronPattern.Next(pattern, zone, date)!.Value;
            var monday = CronPattern.Next(pattern, zone, friday)!.Value;
            Assert.Equal(DayOfWeek.Friday, friday.DayOfWeek);
            Assert.Equal(DayOfWeek.Monday, monday.DayOfWeek);
            Assert.NotEqual(monday.Offset, friday.Offset);
            Assert.Equal(new TimeOnly(8, 30), TimeOnly.FromDateTime(monday.DateTime));
        }
    }
}
