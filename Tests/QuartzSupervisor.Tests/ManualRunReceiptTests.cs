using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Quartz;
using QuartzSupervisor.Dashboard.Services;
using QuartzSupervisor.Integration;
using Xunit;

namespace QuartzSupervisor.Tests;

public sealed class ManualRunReceiptTests
{
    private static readonly DashboardKey _job = new("billing", "invoices");
    private const string Source = "stock/Default";
    private const string Trigger = "run-one";
    private static readonly DashboardExecution _running = new("active-id", Source, _job.Name, _job.Group, DateTimeOffset.UtcNow, null, false)
    {
        TriggerName = Trigger,
        TriggerGroup = SchedulerDashboardCommands.ManualRunTriggerGroup,
        FireInstanceId = "fire-1",
        InstanceId = "node-1"
    };
    private static readonly DashboardExecution _finished = _running with { Id = "entry-1", CompletedUtc = DateTimeOffset.UtcNow, Status = "Completed" };
    private static DashboardHistory History(params DashboardExecution[] runs) => new(new(runs, false, 0, 2), true, "", null);

    [Fact]
    public void Correlation_needs_both_full_keys_and_the_exact_scheduler()
    {
        var others = new[]
        {
            _running with { SchedulerName = "orders/Default" },
            _running with { TriggerName = "run-two" },
            _running with { TriggerGroup = "regular" },
            _running with { JobGroup = "other" },
            _running with { JobName = "different" }
        };
        Assert.Null(ManualRunReceipt.Match(Source, _job, Trigger, others, History()).Run);
        Assert.Same(_running, ManualRunReceipt.Match(Source, _job, Trigger, [.. others, _running], History()).Run);
        Assert.Same(_finished, ManualRunReceipt.Match(Source, _job, Trigger, [_running], History(_finished)).Run);
        Assert.Null(ManualRunReceipt.Match(Source, _job, null, [_running], History(_finished)).Run);
    }

    [Fact]
    public void Multiple_attempts_or_a_truncated_result_never_claim_success()
    {
        Assert.True(ManualRunReceipt.Match(Source, _job, Trigger, [], History(_finished, _finished with { Id = "entry-2" })).Ambiguous);
        Assert.True(ManualRunReceipt.Match(Source, _job, Trigger, [_running, _running], History()).Ambiguous);
        Assert.True(ManualRunReceipt.Match(Source, _job, Trigger, [_running], History(_finished with { InstanceId = "node-2" })).Ambiguous);
        Assert.True(ManualRunReceipt.Match(Source, _job, Trigger, [_running], History(_finished with { FireInstanceId = "other-fire" })).Ambiguous);
        var page = History(_finished);
        Assert.True(ManualRunReceipt.Match(Source, _job, Trigger, [], page with { Page = page.Page with { HasMore = true } }).Ambiguous);
    }

    [Fact]
    public async Task Lost_reply_is_not_replayed_and_does_not_keep_overrides()
    {
        var commands = DispatchProxy.Create<ISchedulerDashboardCommands, LostReply>();
        var receipt = await ManualRunReceipt.SubmitAsync(commands, Source, _job, CancellationToken.None,
            new Dictionary<string, string> { ["token"] = "private-value" });
        Assert.False(receipt.Accepted);
        Assert.Null(receipt.Trigger);
        Assert.DoesNotContain("private-value", receipt.ToString());
        Assert.Equal(1, ((LostReply)commands).Calls);
    }

    public class LostReply : DispatchProxy
    {
        public int Calls { get; private set; }
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Assert.Equal(nameof(ISchedulerDashboardCommands.TriggerJobAsync), targetMethod!.Name);
            Calls++;
            return Task.FromException(new TimeoutException());
        }
    }

    [Fact]
    public async Task Native_receipts_match_two_distinct_real_triggers_for_the_same_job()
    {
        var services = new ServiceCollection();
        services.AddQuartz(q => q.ConfigureScheduler(o => o.InstanceName = $"receipts-{Guid.NewGuid():N}"));
        services.AddQuartzSupervisorIntegration();
        await using var provider = services.BuildServiceProvider();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        var scheduler = await provider.GetRequiredService<ISchedulerFactory>().GetScheduler(ct);
        try
        {
            var commands = provider.GetRequiredService<ISchedulerDashboardCommands>();
            var key = new JobKey(_job.Name, _job.Group);
            await scheduler.AddJob(JobBuilder.Create<EmptyJob>().WithIdentity(key).StoreDurably().Build(), new(), ct);
            var first = await ManualRunReceipt.SubmitAsync(commands, scheduler.SchedulerName, _job, ct);
            var second = await ManualRunReceipt.SubmitAsync(commands, scheduler.SchedulerName, _job, ct);
            Assert.True(first.Accepted && second.Accepted);
            Assert.NotEqual(first.Trigger, second.Trigger);
            var actual = (await scheduler.QueryTriggers(new TriggerQuery { Job = key, Take = 10 }, ct)).Items;
            Assert.Equal(2, actual.Count);
            Assert.Contains(actual, t => t.Key.Name == first.Trigger && t.Key.Group == SchedulerDashboardCommands.ManualRunTriggerGroup);
            Assert.Contains(actual, t => t.Key.Name == second.Trigger && t.Key.Group == SchedulerDashboardCommands.ManualRunTriggerGroup);
        }
        finally { await scheduler.Shutdown(false, CancellationToken.None); }
    }

    public sealed class EmptyJob : IJob
    {
        public ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }
}
