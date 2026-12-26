using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Quartz;
using Quartz.Impl.Matchers;
using QuartzSupervisor.Bridge;

namespace QuartzSupervisor.Quartz3;

/// <summary>Maps a bounded, authenticated API alongside an existing Quartz 3 host. No Quartz 4 dependency.</summary>
public static class Quartz3ApiExtensions
{
    private static readonly ConditionalWeakTable<IScheduler, Observations> _observations = new();

    public static RouteGroupBuilder MapQuartzSupervisorApi(this IEndpointRouteBuilder endpoints,
        string path = "/quartz-api", bool allowControl = false)
    {
        var group = endpoints.MapGroup(path).RequireAuthorization();
        group.MapGet("/schedulers", async (ISchedulerFactory factory, CancellationToken ct) =>
        {
            var all = await factory.GetAllSchedulers(ct);
            return Results.Ok(all.Select(s => new { Name = s.SchedulerName, Status = Status(s), Adapter = "quartz3", CanOperate = allowControl, Events = true }));
        });
        var targets = group.MapGroup("/schedulers/{scheduler}");
        targets.MapGet("/snapshot", SnapshotAsync);
        targets.MapGet("/events", StreamAsync);
        targets.MapGet("/forecast", ForecastAsync);
        if (allowControl) targets.MapPost("/commands", CommandAsync);
        return group;
    }

    private static string Status(IScheduler scheduler) => scheduler.IsShutdown ? "Shutdown"
        : !scheduler.IsStarted ? "Created" : scheduler.InStandbyMode ? "Standby" : "Running";

    private static async Task<IScheduler?> FindAsync(ISchedulerFactory factory, string scheduler, CancellationToken ct) =>
        (await factory.GetAllSchedulers(ct)).FirstOrDefault(s => s.SchedulerName == scheduler);

    // Send invalidations, never scheduler payloads. A revision counter coalesces bursts and bounds slow clients.
    private static async Task StreamAsync(ISchedulerFactory factory, string scheduler, HttpContext context, CancellationToken ct)
    {
        var source = await FindAsync(factory, scheduler, ct);
        if (source is null) { context.Response.StatusCode = StatusCodes.Status404NotFound; return; }
        var events = Observe(source);
        var response = context.Response;
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-store";
        response.Headers["X-Accel-Buffering"] = "no";
        long sent = -1;
        var keepAlive = 0;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        try
        {
            do
            {
                var current = events.Revision;
                if (current == sent && ++keepAlive < 60) continue;
                await response.WriteAsync(current != sent ? "data: changed\n\n" : ": keep-alive\n\n", ct);
                await response.Body.FlushAsync(ct);
                sent = current;
                keepAlive = 0;
            } while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private static async Task<IResult> SnapshotAsync(ISchedulerFactory factory, string scheduler, CancellationToken ct)
    {
        var source = await FindAsync(factory, scheduler, ct);
        if (source is null) return Results.NotFound();
        var history = Observe(source);
        var metadata = await source.GetMetaData(ct);
        var jobs = new List<BridgeJob>();
        var triggers = new List<BridgeTrigger>();
        foreach (var key in await source.GetJobKeys(GroupMatcher<JobKey>.AnyGroup(), ct))
        {
            var job = await source.GetJobDetail(key, ct);
            if (job is null) continue;
            jobs.Add(new(key.Group, key.Name, job.Description, job.JobType.FullName ?? job.JobType.Name, job.Durable,
                job.RequestsRecovery, job.ConcurrentExecutionDisallowed, job.PersistJobDataAfterExecution));
            foreach (var trigger in await source.GetTriggersOfJob(key, ct))
            {
                var state = await source.GetTriggerState(trigger.Key, ct);
                var simple = trigger as ISimpleTrigger;
                var cron = trigger as ICronTrigger;
                var kind = cron is not null ? "Cron" : simple is not null ? simple.RepeatCount == 0 ? "Once" : "Simple" : trigger.GetType().Name;
                triggers.Add(new(trigger.Key.Group, trigger.Key.Name, key.Group, key.Name, state.ToString(),
                    trigger.GetNextFireTimeUtc(), trigger.GetPreviousFireTimeUtc(), kind, trigger.Description, trigger.StartTimeUtc,
                    trigger.EndTimeUtc, trigger.CalendarName, cron?.CronExpressionString, cron?.TimeZone.Id,
                    simple?.RepeatInterval.TotalSeconds, simple?.RepeatCount, trigger.Priority, trigger.MisfireInstruction));
            }
        }

        var running = await source.GetCurrentlyExecutingJobs(ct);
        var runs = history.Completed().Concat(running.Select(c => Run(c, null, false))).DistinctBy(r => (r.FireId, r.Attempt)).ToArray();
        return Results.Ok(new BridgeSnapshot(source.SchedulerName, Status(source), source.SchedulerInstanceId, metadata.Version,
            metadata.JobStoreType.Name, metadata.JobStoreSupportsPersistence, metadata.JobStoreClustered, metadata.ThreadPoolSize,
            DateTimeOffset.UtcNow, history.Since, jobs.ToArray(), triggers.ToArray(), runs, (await source.GetCalendarNames(ct)).ToArray()));
    }

    private static async Task<IResult> ForecastAsync(ISchedulerFactory factory, string scheduler, DateTimeOffset from, DateTimeOffset to,
        int take, string? group, string? name, string? search, CancellationToken ct)
    {
        var source = await FindAsync(factory, scheduler, ct);
        if (source is null) return Results.NotFound();
        if (take is < 1 or > 10000 || from >= to || to - from > TimeSpan.FromDays(1830)) return Results.BadRequest();
        if (from < DateTimeOffset.UtcNow) from = DateTimeOffset.UtcNow;
        var items = new List<BridgeFire>();
        var budget = 100000;
        IEnumerable<TriggerKey> keys = name is not null && group is not null ? [new TriggerKey(name, group)]
            : await source.GetTriggerKeys(GroupMatcher<TriggerKey>.AnyGroup(), ct);
        foreach (var key in keys)
        {
            if (await source.GetTriggerState(key, ct) is not (TriggerState.Normal or TriggerState.Blocked)) continue;
            var trigger = await source.GetTrigger(key, ct);
            if (trigger?.GetNextFireTimeUtc() is not { } next) continue;
            if (!string.IsNullOrWhiteSpace(search) && !new[] { key.Name, key.Group, trigger.JobKey.Name, trigger.JobKey.Group }
                .Any(s => s.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase))) continue;
            var calendar = trigger.CalendarName is null ? null : await source.GetCalendar(trigger.CalendarName, ct);
            if (next < from && trigger.GetFireTimeAfter(from.AddTicks(-1)) is { } first) next = first;
            while (next >= from && next <= to)
            {
                ct.ThrowIfCancellationRequested();
                if (budget-- <= 0) return Results.Ok(new BridgeForecast(items.ToArray(), true));
                if (calendar is null || calendar.IsTimeIncluded(next))
                {
                    if (items.Count >= take) return Results.Ok(new BridgeForecast(items.ToArray(), true));
                    items.Add(new(key.Group, key.Name, next));
                }
                else if (calendar.GetNextIncludedTimeUtc(next) is var included && included > next)
                    next = included.AddTicks(-1);
                var following = trigger.GetFireTimeAfter(next);
                if (following is null || following <= next) break;
                next = following.Value;
            }
        }
        return Results.Ok(new BridgeForecast(items.ToArray(), false));
    }

    private static async Task<IResult> CommandAsync(ISchedulerFactory factory, string scheduler, BridgeCommand command, CancellationToken ct)
    {
        var source = await FindAsync(factory, scheduler, ct);
        if (source is null) return Results.NotFound();
        if (command.Action == "scheduler.start") await source.Start(ct);
        else if (command.Action == "scheduler.standby") await source.Standby(ct);
        else if (command.Action == "execution.interrupt-request" && command.Name is { Length: > 0 and <= 512 })
            return Results.Ok(await source.Interrupt(command.Name, ct));
        else
        {
            if (string.IsNullOrWhiteSpace(command.Group) || string.IsNullOrWhiteSpace(command.Name)
                || command.Group.Length > 200 || command.Name.Length > 200) return Results.BadRequest();
            var job = new JobKey(command.Name, command.Group);
            var trigger = new TriggerKey(command.Name, command.Group);
            switch (command.Action)
            {
                case "job.run":
                    await source.ScheduleJob(TriggerBuilder.Create().WithIdentity($"run-{Guid.NewGuid():N}", "QuartzSupervisor.ManualRuns")
                        .ForJob(job).StartNow().Build(), ct);
                    break;
                case "job.pause": await source.PauseJob(job, ct); break;
                case "job.resume": await source.ResumeJob(job, ct); break;
                case "trigger.pause": await source.PauseTrigger(trigger, ct); break;
                case "trigger.resume": await source.ResumeTrigger(trigger, ct); break;
                case "trigger.reset": await source.ResetTriggerFromErrorState(trigger, ct); break;
                default: return Results.BadRequest();
            }
        }
        await Observe(source).Changed();
        return Results.Ok(true);
    }

    private static Observations Observe(IScheduler source)
    {
        lock (_observations)
        {
            if (_observations.TryGetValue(source, out var existing)) return existing;
            var listener = new Observations();
            source.ListenerManager.AddJobListener(listener, GroupMatcher<JobKey>.AnyGroup());
            _observations.Add(source, listener);
            return listener;
        }
    }

    private static BridgeRun Run(IJobExecutionContext context, DateTimeOffset? end, bool failed) => new(
        context.Scheduler.SchedulerInstanceId, context.FireInstanceId, context.RefireCount,
        context.JobDetail.Key.Group, context.JobDetail.Key.Name, context.Trigger.Key.Group, context.Trigger.Key.Name,
        context.FireTimeUtc, context.ScheduledFireTimeUtc, end, failed);

    private sealed class Observations : IJobListener
    {
        private readonly Queue<BridgeRun> _entries = new();
        private long _revision;
        public long Revision => Interlocked.Read(ref _revision);
        public Task Changed() { Interlocked.Increment(ref _revision); return Task.CompletedTask; }
        public string Name => "QuartzSupervisor.Observations";
        public DateTimeOffset Since { get; } = DateTimeOffset.UtcNow;
        public BridgeRun[] Completed() { lock (_entries) return _entries.ToArray(); }
        public Task JobToBeExecuted(IJobExecutionContext context, CancellationToken cancellationToken) => Changed();
        public Task JobExecutionVetoed(IJobExecutionContext context, CancellationToken cancellationToken) => Changed();
        public Task JobWasExecuted(IJobExecutionContext context, JobExecutionException? jobException, CancellationToken cancellationToken)
        {
            var cancelled = context.CancellationToken.IsCancellationRequested;
            var entry = Run(context, DateTimeOffset.UtcNow, !cancelled && jobException is not null) with { Cancelled = cancelled };
            lock (_entries)
            {
                _entries.Enqueue(entry);
                while (_entries.Count > 500) _entries.Dequeue();
            }
            return Changed();
        }
    }
}
