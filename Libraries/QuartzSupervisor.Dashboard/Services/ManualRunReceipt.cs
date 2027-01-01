using QuartzSupervisor.Integration;

namespace QuartzSupervisor.Dashboard.Services;

/// <summary>A circuit-local receipt, with no parameter values or execution diagnostics.</summary>
internal sealed record ManualRunReceipt(string Scheduler, DashboardKey Job, string? Trigger, bool Accepted)
{
    internal static async Task<ManualRunReceipt> SubmitAsync(ISchedulerDashboardCommands commands, string scheduler,
        DashboardKey job, CancellationToken ct, IReadOnlyDictionary<string, string>? parameters = null)
    {
        string? trigger = null;
        try
        {
            if (commands is SchedulerDashboardCommands native)
            {
                var accepted = await native.TriggerTrackedAsync(scheduler, job.Group, job.Name, ct, parameters, name => trigger = name);
                return new(scheduler, job, trigger, accepted);
            }

            await commands.TriggerJobAsync(scheduler, job.Group, job.Name, ct, parameters);
            return new(scheduler, job, null, true);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && CommandOutcome.Explain(ex) == CommandOutcome.Unknown)
        {
            // A response can be lost after Quartz has already started the job. Never replay.
            return new(scheduler, job, trigger, false);
        }
    }

    internal static (DashboardExecution? Run, bool Ambiguous) Match(string scheduler, DashboardKey job, string? trigger,
        IEnumerable<DashboardExecution> running, DashboardHistory history)
    {
        if (string.IsNullOrEmpty(trigger) || history.Page.HasMore) return (null, true);
        bool Exact(DashboardExecution run) => run.SchedulerName == scheduler && run.JobGroup == job.Group &&
            run.JobName == job.Name && run.TriggerGroup == SchedulerDashboardCommands.ManualRunTriggerGroup && run.TriggerName == trigger;
        var active = running.Where(Exact).Take(2).ToArray();
        var finished = history.Available ? history.Page.Items.Where(Exact).Take(2).ToArray() : [];
        if (active.Length > 1 || finished.Length > 1) return (null, true);
        // The job can finish between reads. Require the exact fire ID on the same node
        // before merging a running observation with a completed one.
        if (active.Length == 1 && finished.Length == 1 && (string.IsNullOrEmpty(active[0].FireInstanceId) ||
            active[0].FireInstanceId != finished[0].FireInstanceId || active[0].InstanceId != finished[0].InstanceId))
            return (null, true);
        return (finished.FirstOrDefault() ?? active.FirstOrDefault(), false);
    }
}
