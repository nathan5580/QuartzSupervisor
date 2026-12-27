using System.Globalization;
using Quartz;

namespace QuartzSupervisor.Dashboard.Services;

internal enum CronMode { Seconds, Minutes, Hours, Daily, Weekdays, Weekly, Monthly, FirstWeekday, LastWeekday, LastDay, Advanced }

/// <summary>Convert the supported presets both ways. Unrecognized syntax always stays in the raw editor.</summary>
internal sealed record CronPattern(CronMode Mode, int Step = 1, int Hour = 9, int Minute = 0, int Day = 1, int Days = 31)
{
    internal static IReadOnlyList<string> Week { get; } = ["MON", "TUE", "WED", "THU", "FRI", "SAT", "SUN"];
    internal bool UsesStep => Mode is CronMode.Seconds or CronMode.Minutes or CronMode.Hours;
    internal int MaximumStep => Mode == CronMode.Hours ? 23 : 59;
    internal string Clock => FormattableString.Invariant($"{Hour:00}:{Minute:00}");
    private string Selected => string.Join(',', Week.Where((_, i) => (Days & (1 << i)) != 0));
    internal string Build()
    {
        if (Hour is < 0 or > 23 || Minute is < 0 or > 59 || Day is < 1 or > 31 || Days is < 1 or > 127
            || Step < 1 || Step > MaximumStep)
            throw new InvalidOperationException("The selected time or interval is outside the Quartz range.");

        return FormattableString.Invariant(Mode switch
        {
            CronMode.Seconds => $"0/{Step} * * * * ?",
            CronMode.Minutes => $"0 0/{Step} * * * ?",
            CronMode.Hours => $"0 {Minute} 0/{Step} * * ?",
            CronMode.Daily => $"0 {Minute} {Hour} * * ?",
            CronMode.Weekdays => $"0 {Minute} {Hour} ? * MON-FRI",
            CronMode.Weekly => $"0 {Minute} {Hour} ? * {Selected}",
            CronMode.Monthly => $"0 {Minute} {Hour} {Day} * ?",
            CronMode.FirstWeekday => $"0 {Minute} {Hour} 1W * ?",
            CronMode.LastWeekday => $"0 {Minute} {Hour} LW * ?",
            CronMode.LastDay => $"0 {Minute} {Hour} L * ?",
            _ => throw new InvalidOperationException("Advanced expressions are entered directly.")
        });
    }

    internal string Describe(DashboardText text) => Mode switch
    {
        CronMode.Seconds => Step == 1 ? text["Every second"] : text.Format("Every {0} seconds from the start of each minute", Step),
        CronMode.Minutes => Step == 1 ? text["Every minute"] : text.Format("Every {0} minutes from the start of each hour", Step),
        CronMode.Hours => Step == 1 ? text.Format("Hourly at minute {0}", Minute.ToString("00")) : text.Format("Every {0} hours from 00:{1} each day", Step, Minute.ToString("00")),
        CronMode.Daily => text.Format("Every day at {0}", Clock),
        CronMode.Weekdays => text.Format("Monday to Friday at {0}", Clock),
        CronMode.Weekly => text.Format("{0} at {1}", string.Join(", ", Selected.Split(',').Select(day => text[day])), Clock),
        CronMode.Monthly => text.Format("On day {0} of each month at {1}", Day, Clock),
        CronMode.FirstWeekday => text.Format("First weekday of each month at {0}", Clock),
        CronMode.LastWeekday => text.Format("Last weekday of each month at {0}", Clock),
        CronMode.LastDay => text.Format("Last day of each month at {0}", Clock),
        _ => text["Custom Quartz schedule"]
    };

    internal static CronPattern Read(string text)
    {
        var advanced = new CronPattern(CronMode.Advanced);
        if (text.Length > 200) return advanced;
        var fields = text.ToUpperInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 6 || fields[4] != "*") return advanced;
        static int Number(string field) => int.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : -1;
        static int Interval(string field) => field is "*" ? 1 :
            field.StartsWith("0/", StringComparison.Ordinal) || field.StartsWith("*/", StringComparison.Ordinal) ? Number(field[2..]) : -1;
        if (fields[3] == "*" && fields[5] == "?")
        {
            if (fields[1] == "*" && fields[2] == "*" && Interval(fields[0]) is > 0 and < 60)
                return new(CronMode.Seconds, Interval(fields[0]));
            if (fields[0] == "0" && fields[2] == "*" && Interval(fields[1]) is > 0 and < 60)
                return new(CronMode.Minutes, Interval(fields[1]));
            if (fields[0] == "0" && Number(fields[1]) is >= 0 and < 60 && Interval(fields[2]) is > 0 and < 24)
                return new(CronMode.Hours, Interval(fields[2]), Minute: Number(fields[1]));
        }
        var hour = Number(fields[2]);
        var minute = Number(fields[1]);
        if (fields[0] != "0" || hour is < 0 or > 23 || minute is < 0 or > 59) return advanced;
        if (fields[5] == "?")
        {
            var day = Number(fields[3]);
            if (day is >= 1 and <= 31) return new(CronMode.Monthly, Hour: hour, Minute: minute, Day: day);
            var mode = fields[3] switch
            {
                "*" => CronMode.Daily,
                "1W" => CronMode.FirstWeekday,
                "LW" => CronMode.LastWeekday,
                "L" => CronMode.LastDay,
                _ => CronMode.Advanced
            };
            return new(mode, Hour: hour, Minute: minute);
        }
        if (fields[3] != "?") return advanced;
        if (fields[5] == "MON-FRI") return new(CronMode.Weekdays, Hour: hour, Minute: minute);
        int days = 0;
        foreach (var day in fields[5].Split(','))
        {
            int index = 0;
            while (index < Week.Count && Week[index] != day) index++;
            if (index == Week.Count) return advanced;
            days |= 1 << index;
        }
        return new(CronMode.Weekly, Hour: hour, Minute: minute, Days: days);
    }

    internal static TimeZoneInfo? Zone(string zone)
    {
        if (zone.Length is 0 or > 200) return null;
        return TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var found) ? found : null;
    }

    internal static DateTimeOffset? Next(string text, TimeZoneInfo zone, DateTimeOffset from)
    {
        if (text.Length > 200 || !CronExpression.TryParse(text, out var expression)) return null;
        expression = expression.WithTimeZone(zone);
        return expression.GetNextValidTimeAfter(from) is { } time ? TimeZoneInfo.ConvertTime(time, zone) : null;
    }
}
