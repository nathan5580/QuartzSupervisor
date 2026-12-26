namespace QuartzSupervisor.Dashboard.Services;

internal static class DashboardTime
{
    internal static string Duration(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero) return "—";
        return elapsed.TotalHours >= 1 ? $"{(int)elapsed.TotalHours}h {elapsed.Minutes}m"
            : elapsed.TotalMinutes >= 1 ? $"{elapsed.Minutes}m {elapsed.Seconds}s"
            : elapsed.TotalSeconds >= 1 ? $"{elapsed.TotalSeconds:0.#}s" : $"{elapsed.TotalMilliseconds:0}ms";
    }
}
