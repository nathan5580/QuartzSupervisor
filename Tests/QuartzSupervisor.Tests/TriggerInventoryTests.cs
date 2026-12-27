using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Quartz;
using QuartzSupervisor.Integration;
using Xunit;

namespace QuartzSupervisor.Tests;

public sealed class TriggerInventoryTests
{
    private sealed class TestJob : IJob
    {
        public ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    private sealed class Gate : ISchedulerDashboardAccess
    {
        public bool Authorized { get; set; }
        public ValueTask<string> AuthorizeAsync(string schedulerName, DashboardPermission permission, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Authorized ? ValueTask.FromResult("viewer") : throw new UnauthorizedAccessException();
        }
    }

    [Theory]
    [InlineData(true, 10, 500, true)]
    [InlineData(false, 10, 500, false)]
    [InlineData(true, 0, 500, false)]
    [InlineData(true, 10, 499, false)]
    public async Task Reuse_is_bounded_reauthorized_and_invalidated_by_external_Quartz_changes(bool live, int seconds, int size, bool reusable)
    {
        const string Group = "inventory";
        var name = $"Inventory-{Guid.NewGuid():N}";
        var services = new ServiceCollection();
        services.AddQuartz(q =>
        {
            q.ConfigureScheduler(s => s.InstanceName = name);
            q.UseInMemoryStore();
        });
        services.AddScoped<ISchedulerDashboardAccess, Gate>();
        services.AddQuartzSupervisorIntegration(o =>
        {
            o.InventoryCacheDuration = TimeSpan.FromSeconds(seconds);
            o.LiveUpdates = live;
        });
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var cache = provider.GetRequiredService<TriggerInventoryCache>();
        var scheduler = await provider.GetRequiredService<ISchedulerFactory>().GetScheduler();
        try
        {
            var job = JobBuilder.Create<TestJob>().WithIdentity("one", Group).Build();
            var first = DateTimeOffset.UtcNow.AddDays(1);
            var triggers = Enumerable.Range(0, size).Reverse().Select(i => TriggerBuilder.Create()
                .WithIdentity($"tick-{i:D4}", Group).ForJob(job.Key).StartAt(first)
                .WithSimpleSchedule(TimeSpan.FromDays(7)).Build()).ToArray();
            await scheduler.ScheduleJobs(new Dictionary<IJobDetail, IReadOnlyCollection<ITrigger>> { [job] = triggers }, new(), default);
            await scheduler.Start();
            await using var scope = provider.CreateAsyncScope();
            var service = scope.ServiceProvider;
            var gate = (Gate)service.GetRequiredService<ISchedulerDashboardAccess>();
            gate.Authorized = true;
            var query = service.GetRequiredService<ISchedulerDashboardQueries>();
            Assert.Equal(size, Assert.Single((await query.GetJobsAsync(name, null, 0, default)).Items).TriggerCount);
            var entry = cache.Current(scheduler);
            Assert.Equal(reusable, entry is not null);
            var firstRead = await query.GetOverviewAsync(name, default);
            Assert.Equal(1, firstRead.JobCount);
            Assert.Equal(size, firstRead.TriggerCount);
            Assert.Equal("tick-0000", firstRead.UpcomingTriggers[0].Name);
            Assert.Same(entry, cache.Current(scheduler));
            var finalPage = await query.GetTriggersAsync(name, null, size - 1, default);
            Assert.Equal($"tick-{size - 1:D4}", Assert.Single(finalPage.Items).Name);
            Assert.False(finalPage.HasMore);
            var filtered = await query.GetTriggersAsync(name, "tick-0011", 0, default);
            Assert.Equal("tick-0011", Assert.Single(filtered.Items).Name);
            gate.Authorized = false;
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => query.GetOverviewAsync(name, default));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => query.GetTriggersAsync(name, null, 0, default));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => query.GetJobsAsync(name, null, 0, default));
            gate.Authorized = true;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => query.GetOverviewAsync(name, new CancellationToken(true)));

            await scheduler.PauseTrigger(new TriggerKey("tick-0000", Group), default);
            Assert.Null(cache.Current(scheduler));
            Assert.Equal("tick-0001", (await query.GetOverviewAsync(name, default)).UpcomingTriggers[0].Name);
            Assert.Equal("Paused", (await query.GetTriggersAsync(name, null, 0, default)).Items[0].State);

            await scheduler.AddJob(JobBuilder.Create<TestJob>().WithIdentity("durable", Group).StoreDurably().Build(), new(), default);
            Assert.Null(cache.Current(scheduler));
            Assert.Equal(2, (await query.GetOverviewAsync(name, default)).JobCount);
            await scheduler.Clear();
            Assert.Equal(0, (await query.GetOverviewAsync(name, default)).TriggerCount);
            Assert.Null(cache.Current(scheduler));
        }
        finally { await scheduler.Shutdown(false); }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(11)]
    public void Invalid_reuse_windows_fail_options_validation(int seconds)
    {
        var services = new ServiceCollection();
        services.AddQuartzSupervisorIntegration(o => o.InventoryCacheDuration = TimeSpan.FromSeconds(seconds));
        using var provider = services.BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<SchedulerDashboardOptions>());
    }
}
