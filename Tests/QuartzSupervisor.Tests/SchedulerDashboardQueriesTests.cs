using Microsoft.Extensions.DependencyInjection;
using Quartz;
using Quartz.Extensibility;
using QuartzSupervisor.Integration;
using Xunit;

namespace QuartzSupervisor.Tests;

public sealed class SchedulerDashboardQueriesTests : IAsyncLifetime
{
    private const int ItemCount = 52;

    [Fact]
    public async Task Timeline_keeps_overlapping_runs_and_reports_limited_lookback()
    {
        var store = _services.GetRequiredService<IExecutionHistoryStore>();
        var name = _scheduler.SchedulerName;
        var now = DateTimeOffset.UtcNow;
        _services.GetRequiredService<SchedulerDashboardOptions>().MaxTimelineItems = 10;
        for (var i = 0; i < 201; i++)
            await store.AddExecution(new(name, "node", "archive", "old", "group", "past",
                now.AddSeconds(i - 360), TimeSpan.FromSeconds(1), false, null)
            { EntryId = $"entry-{i}" }, _ct);
        await store.AddExecution(new(name, "node", "jobs", "long-running", "group", "overlap",
            now.AddMinutes(-1), TimeSpan.FromSeconds(57), false, null)
        { EntryId = "crossing" }, _ct);

        var timeline = await _queries.GetTimelineAsync(name, now.AddSeconds(-10), now, "long-running", _ct);
        Assert.Equal("long-running", Assert.Single(timeline.Executions).JobName);
        Assert.True(timeline.Truncated);
        Assert.Contains("latest 200 starts", timeline.Coverage);
    }
    private readonly CancellationToken _ct = CancellationToken.None;
    private IScheduler _scheduler = null!;
    private ServiceProvider _services = null!;
    private ISchedulerDashboardQueries _queries = null!;
    private ISchedulerDashboardCommands _commands = null!;
    private DateTimeOffset _firstFire;
    private readonly List<IScheduler> _namedSchedulers = [];

    public async Task InitializeAsync()
    {
        var services = new ServiceCollection();
        services.AddQuartz(quartz =>
        {
            quartz.ConfigureScheduler(options => options.InstanceName = $"QuartzSupervisorTests-{Guid.NewGuid():N}");
            quartz.UseDefaultThreadPool(maxConcurrency: 1);
            quartz.UseInMemoryStore();
        });
        services.AddQuartz("zeta", quartz => quartz.UseInMemoryStore());
        services.AddQuartz("alpha", quartz => quartz.UseInMemoryStore());
        services.AddQuartzSupervisorIntegration();
        _services = services.BuildServiceProvider();
        _scheduler = await _services.GetRequiredService<ISchedulerFactory>().GetScheduler(_ct);
        await _scheduler.Start(_ct);
        foreach (var name in new[] { "alpha", "zeta" })
        {
            var factory = _services.GetRequiredKeyedService<ISchedulerFactory>(name);
            var scheduler = await factory.GetScheduler(_ct);
            await scheduler.Start(_ct);
            _namedSchedulers.Add(scheduler);
        }
        _queries = _services.GetRequiredService<ISchedulerDashboardQueries>();
        _commands = _services.GetRequiredService<ISchedulerDashboardCommands>();

        _firstFire = DateTimeOffset.UtcNow.AddHours(1);
        for (var index = 0; index < ItemCount; index++)
        {
            var key = new JobKey($"job-{index:D2}", "jobs");
            var job = JobBuilder.Create<NoopJob>().WithIdentity(key).Build();

            var trigger = TriggerBuilder.Create()
                .WithIdentity($"trigger-{index:D2}", "triggers")
                .ForJob(key)
                .StartAt(_firstFire.AddMinutes(ItemCount - 1 - index))
                .WithSimpleSchedule(schedule => schedule.WithInterval(TimeSpan.FromHours(1)).RepeatForever())
                .Build();
            await _scheduler.ScheduleJob(job, trigger, default, _ct);
        }
    }

    [Fact]
    public async Task Scheduler_list_includes_named_schedulers_in_name_order()
    {
        var schedulers = await _queries.GetSchedulersAsync(_ct);

        Assert.Equal(new[] { "alpha", _scheduler.SchedulerName, "zeta" }, schedulers.Select(scheduler => scheduler.Name));
    }

    [Fact]
    public async Task Overview_returns_counts_and_five_soonest_triggers()
    {
        var overview = await _queries.GetOverviewAsync(_scheduler.SchedulerName, _ct);

        Assert.Equal(ItemCount, overview.JobCount);
        Assert.Equal(ItemCount, overview.TriggerCount);
        Assert.Equal(5, overview.UpcomingTriggers.Count);
        Assert.Equal("trigger-51", overview.UpcomingTriggers[0].Name);
        Assert.Equal("trigger-47", overview.UpcomingTriggers[4].Name);
        Assert.Equal(_firstFire, overview.UpcomingTriggers[0].NextFireTimeUtc);
        Assert.Equal(_firstFire.AddMinutes(4), overview.UpcomingTriggers[4].NextFireTimeUtc);
    }

    [Fact]
    public async Task Job_and_trigger_pages_have_stable_boundaries_and_trimmed_filters()
    {
        var firstJobs = await _queries.GetJobsAsync(_scheduler.SchedulerName, null, 0, _ct);
        var lastJobs = await _queries.GetJobsAsync(_scheduler.SchedulerName, null, 50, _ct);
        var matchingJobs = await _queries.GetJobsAsync(_scheduler.SchedulerName, " job-03 ", 0, _ct);
        var firstTriggers = await _queries.GetTriggersAsync(_scheduler.SchedulerName, null, 0, _ct);
        var lastTriggers = await _queries.GetTriggersAsync(_scheduler.SchedulerName, null, 50, _ct);
        var matchingTriggers = await _queries.GetTriggersAsync(_scheduler.SchedulerName, " trigger-03 ", 0, _ct);

        Assert.Equal(50, firstJobs.Items.Count);
        Assert.True(firstJobs.HasMore);
        Assert.Equal("job-00", firstJobs.Items[0].Name);
        Assert.Equal("job-49", firstJobs.Items[^1].Name);
        Assert.Equal(new[] { "job-50", "job-51" }, lastJobs.Items.Select(job => job.Name));
        Assert.False(lastJobs.HasMore);
        Assert.Equal(new[] { "job-03" }, matchingJobs.Items.Select(job => job.Name));

        Assert.Equal(50, firstTriggers.Items.Count);
        Assert.True(firstTriggers.HasMore);
        Assert.Equal("trigger-00", firstTriggers.Items[0].Name);
        Assert.Equal(new[] { "trigger-50", "trigger-51" }, lastTriggers.Items.Select(trigger => trigger.Name));
        Assert.False(lastTriggers.HasMore);
        Assert.Equal(new[] { "trigger-03" }, matchingTriggers.Items.Select(trigger => trigger.Name));
    }

    [Fact]
    public async Task Negative_page_offsets_are_rejected()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            _queries.GetJobsAsync(_scheduler.SchedulerName, null, -1, _ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            _queries.GetTriggersAsync(_scheduler.SchedulerName, null, -1, _ct));
    }

    [Fact]
    public async Task Unknown_scheduler_is_reported_instead_of_returning_an_empty_result()
    {
        var error = await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            _queries.GetJobsAsync("not-registered", null, 0, _ct));

        Assert.Contains("not-registered", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Scheduler_can_enter_standby_and_start_again()
    {
        await _commands.StandbySchedulerAsync(_scheduler.SchedulerName, _ct);
        Assert.Equal("Standby", (await _scheduler.GetStatus(_ct)).ToString());

        await _commands.StartSchedulerAsync(_scheduler.SchedulerName, _ct);
        Assert.Equal("Running", (await _scheduler.GetStatus(_ct)).ToString());
    }

    [Fact]
    public async Task External_Quartz_changes_publish_dashboard_updates()
    {
        await _queries.GetSchedulersAsync(_ct);
        var updates = _services.GetRequiredService<ISchedulerDashboardUpdates>();
        var changed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(string schedulerName) { if (schedulerName == _scheduler.SchedulerName) changed.TrySetResult(schedulerName); }
        updates.Changed += OnChanged;

        try
        {
            await _scheduler.PauseTrigger(new TriggerKey("trigger-00", "triggers"), _ct);
            Assert.Equal(_scheduler.SchedulerName, await changed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            updates.Changed -= OnChanged;
        }
    }
    [Fact]
    public async Task Job_and_trigger_pause_commands_change_trigger_state()
    {
        var jobKey = new JobKey("job-00", "jobs");
        var triggerKey = new TriggerKey("trigger-00", "triggers");

        await _commands.PauseJobAsync(_scheduler.SchedulerName, jobKey.Group, jobKey.Name, _ct);
        Assert.Equal(TriggerState.Paused, await _scheduler.GetTriggerState(triggerKey, _ct));
        await _commands.ResumeJobAsync(_scheduler.SchedulerName, jobKey.Group, jobKey.Name, _ct);
        Assert.Equal(TriggerState.Normal, await _scheduler.GetTriggerState(triggerKey, _ct));

        await _commands.PauseTriggerAsync(_scheduler.SchedulerName, triggerKey.Group, triggerKey.Name, _ct);
        Assert.Equal(TriggerState.Paused, await _scheduler.GetTriggerState(triggerKey, _ct));
        await _commands.ResumeTriggerAsync(_scheduler.SchedulerName, triggerKey.Group, triggerKey.Name, _ct);
        Assert.Equal(TriggerState.Normal, await _scheduler.GetTriggerState(triggerKey, _ct));
    }
    [Fact]
    public async Task Bulk_trigger_actions_deduplicate_keys_and_report_missing_deletes()
    {
        var first = new DashboardKey("triggers", "trigger-00");
        var second = new DashboardKey("triggers", "trigger-01");
        var missing = new DashboardKey("triggers", "missing");

        var paused = await _commands.BulkTriggersAsync(_scheduler.SchedulerName, [first, missing, first, second], "pause", _ct);

        Assert.Equal(
            [new BulkResult(first.Group, first.Name, true, null), new BulkResult(missing.Group, missing.Name, true, null), new BulkResult(second.Group, second.Name, true, null)],
            paused);
        Assert.Equal(TriggerState.Paused, await _scheduler.GetTriggerState(new TriggerKey(first.Name, first.Group), _ct));
        Assert.Equal(TriggerState.Paused, await _scheduler.GetTriggerState(new TriggerKey(second.Name, second.Group), _ct));

        var deleted = await _commands.BulkTriggersAsync(_scheduler.SchedulerName, [first, missing, first], "delete", _ct);

        Assert.Equal(
            [new BulkResult(first.Group, first.Name, true, null), new BulkResult(missing.Group, missing.Name, false, "No matching object remains.")],
            deleted);
        Assert.Null(await _scheduler.GetTrigger(new TriggerKey(first.Name, first.Group), _ct));
        Assert.NotNull(await _scheduler.GetTrigger(new TriggerKey(second.Name, second.Group), _ct));
    }

    [Fact]
    public async Task Bulk_trigger_validation_precedes_every_mutation()
    {
        var first = new TriggerKey("trigger-00", "triggers");

        await Assert.ThrowsAsync<ArgumentException>(() => _commands.BulkTriggersAsync(_scheduler.SchedulerName,
            [new DashboardKey(first.Group, first.Name), new DashboardKey("triggers", " ")], "delete", _ct));

        Assert.NotNull(await _scheduler.GetTrigger(first, _ct));
        Assert.Equal(TriggerState.Normal, await _scheduler.GetTriggerState(first, _ct));
    }


    [Fact]
    public async Task Trigger_now_publishes_running_and_completed_execution_durations()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        BlockingJob.Started = started;
        BlockingJob.Release = release;
        var key = new JobKey("manual", "commands");
        await _scheduler.AddJob(JobBuilder.Create<BlockingJob>().WithIdentity(key).StoreDurably().Build(), new AddJobOptions(), _ct);

        try
        {
            await _commands.TriggerJobAsync(_scheduler.SchedulerName, key.Group, key.Name, _ct);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var running = Assert.Single(await _queries.GetRunningAsync(_scheduler.SchedulerName, _ct),
                run => run.JobName == key.Name);
            Assert.Null(running.CompletedUtc);
            Assert.True(running.IsManualRun);
            var manualTriggers = await _queries.GetTriggersAsync(_scheduler.SchedulerName, "run-", 0, _ct);
            var manualTrigger = Assert.Single(manualTriggers.Items);
            Assert.True(manualTrigger.IsManualRun);
            Assert.Equal("QuartzSupervisor.ManualRuns", manualTrigger.Group);
            Assert.Equal(key.Name, manualTrigger.JobName);

            await Task.Delay(150);
            release.TrySetResult();
            DashboardExecution? finished = null;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (finished is null)
            {
                var history = await _queries.GetHistoryAsync(_scheduler.SchedulerName, new ExecutionFilter { JobGroup = key.Group, JobName = key.Name }, timeout.Token);
                finished = history.Page.Items.FirstOrDefault();
                if (finished is null) await Task.Delay(20, timeout.Token);
            }
            Assert.True(finished.IsManualRun);

            Assert.Equal(running.TriggerName, finished.TriggerName);
            Assert.Equal(running.InstanceId, finished.InstanceId);
            Assert.NotNull(running.FireInstanceId);
            Assert.NotNull(finished.EntryId);
            Assert.Equal(finished.Id, (await _queries.GetExecutionAsync(_scheduler.SchedulerName, finished.Id, _ct))?.Id);
            Assert.Equal(finished.Id, (await _queries.GetExecutionAsync(_scheduler.SchedulerName, running.Id, _ct))?.Id);
            Assert.True(finished.CompletedUtc > finished.StartedUtc);
            Assert.True(finished.CompletedUtc - finished.StartedUtc >= TimeSpan.FromMilliseconds(100));
            Assert.False(finished.IsError);
        }
        finally
        {
            release.TrySetResult();
            BlockingJob.Started = null;
            BlockingJob.Release = null;
        }
    }

    [Fact]
    public async Task Delete_commands_remove_jobs_and_triggers_and_preserve_missing_result()
    {
        var jobKey = new JobKey("job-00", "jobs");
        var triggerKey = new TriggerKey("trigger-00", "triggers");
        Assert.True(await _commands.DeleteJobAsync(_scheduler.SchedulerName, jobKey.Group, jobKey.Name, _ct));
        Assert.Null(await _scheduler.GetJobDetail(jobKey, _ct));
        Assert.Null(await _scheduler.GetTrigger(triggerKey, _ct));

        Assert.False(await _commands.DeleteJobAsync(_scheduler.SchedulerName, jobKey.Group, jobKey.Name, _ct));
        Assert.True(await _commands.DeleteTriggerAsync(_scheduler.SchedulerName, "triggers", "trigger-01", _ct));
        Assert.Null(await _scheduler.GetTrigger(new TriggerKey("trigger-01", "triggers"), _ct));
        Assert.Null(await _scheduler.GetJobDetail(new JobKey("job-01", "jobs"), _ct));
    }

    [Fact]
    public async Task Commands_reject_unknown_schedulers_and_honor_cancellation()
    {
        var error = await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            _commands.StartSchedulerAsync("not-registered", _ct));
        Assert.Contains("not-registered", error.Message, StringComparison.Ordinal);

        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _commands.StandbySchedulerAsync(_scheduler.SchedulerName, cancellation.Token));
    }


    public async Task DisposeAsync()
    {
        await _scheduler.Shutdown(waitForJobsToComplete: true, _ct);
        foreach (var scheduler in _namedSchedulers)
            await scheduler.Shutdown(waitForJobsToComplete: true, _ct);
        await _services.DisposeAsync();
    }

    private sealed class BlockingJob : IJob
    {
        public static TaskCompletionSource? Started { get; set; }
        public static TaskCompletionSource? Release { get; set; }

        public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken)
        {
            Started?.TrySetResult();
            if (Release is { } release)
                await release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class NoopJob : IJob
    {
        public ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }
}
