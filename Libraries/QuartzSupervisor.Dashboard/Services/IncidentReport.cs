using QuartzSupervisor.Integration;

namespace QuartzSupervisor.Dashboard.Services;

internal sealed record IncidentReport(SupervisorAlert[] Items, int Sources, int Unavailable, bool Partial, DateTimeOffset? OldestSample)
{
    internal static readonly IncidentReport Empty = new([], 0, 0, false, null);

    internal static async Task<IncidentReport> ReadAsync(string[] sources,
        Func<string, CancellationToken, Task<AlertSnapshot>> read, CancellationToken ct)
    {
        var next = new List<SupervisorAlert>();
        var missing = 0;
        var partial = false;
        DateTimeOffset? oldest = null;
        foreach (var name in sources)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var snapshot = await read(name, ct);
                next.AddRange(snapshot.Items.Where(a => a.Scheduler == name));
                partial |= snapshot.Partial;
                if (snapshot.ObservedUtc is { } time && (oldest is null || time < oldest)) oldest = time;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Even access to the scheduler name may have been withdrawn. Never reuse old rows.
                missing++;
            }
        }
        ct.ThrowIfCancellationRequested();
        return new(next.OrderByDescending(a => a.Active).ThenByDescending(a => a.ResolvedUtc ?? a.OpenedUtc).ToArray(),
            sources.Length, missing, partial || missing > 0, oldest);
    }

    internal static (string Page, Dictionary<string, string?> Query) Destination(SupervisorAlert alert)
    {
        if (alert.Target is not null && alert.Resource is { } key)
            return (alert.Kind == AlertKind.Misfire ? "trigger" : "job", new() { ["group"] = key.Group, ["name"] = key.Name });

        // A redacted target must not be reconstructed from display text or diagnostics.
        var instant = alert.ResolvedUtc ?? alert.OpenedUtc;
        return ("timeline", new() { ["from"] = instant.AddMinutes(-15).ToString("O"), ["to"] = instant.AddMinutes(1).ToString("O") });
    }
}
