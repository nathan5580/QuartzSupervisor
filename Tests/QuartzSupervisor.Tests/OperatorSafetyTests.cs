using System.Net;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Quartz;
using QuartzSupervisor.Dashboard;
using QuartzSupervisor.Dashboard.Services;
using QuartzSupervisor.Integration;
using Xunit;

namespace QuartzSupervisor.Tests;

public sealed class OperatorSafetyTests
{
    private sealed class Access : ISchedulerDashboardAccess
    {
        public string? Actor { get; set; } = "operator";
        public ValueTask<string> AuthorizeAsync(string schedulerName, DashboardPermission permission, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Actor ?? throw new UnauthorizedAccessException());
        }
    }

    private sealed class Navigation : NavigationManager
    {
        public Navigation() => Initialize("https://example.test/ops/", "https://example.test/ops/jobs?scheduler=stock%2FBilling");
    }

    private sealed class Confirm(Action onConfirm) : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            OperatorSafetyTests.Complete<TValue>(onConfirm, identifier);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            OperatorSafetyTests.Complete<TValue>(onConfirm, identifier);
    }

    private static ValueTask<TValue> Complete<TValue>(Action onConfirm, string identifier)
    {
        Assert.Equal("quartzSupervisorConfirm", identifier);
        onConfirm();
        return ValueTask.FromResult((TValue)(object)true);
    }

    [Fact]
    public async Task Confirmation_is_bound_to_the_exact_target_even_if_the_operator_switches_back()
    {
        var options = new QuartzSupervisorOptions { Path = "/ops", ReadOnly = false };
        options.Management.Apis.Add(new QuartzApi("stock") { Environment = "Staging" });
        options.Management.Apis.Add(new QuartzApi("orders") { Environment = "Production", ReadOnly = true });
        var context = new DashboardContext(new Navigation(), new HttpContextAccessor(), options, new Access());
        const string target = "stock/Billing";
        Assert.Equal("Staging · stock/Billing", context.CommandTarget(target));
        Assert.Equal("Production · orders/Billing", context.CommandTarget("orders/Billing"));
        Assert.True(await context.ConfirmAsync(new Confirm(() => { }), target, "Test", "Detail", "OK"));
        var js = new Confirm(() =>
        {
            context.SchedulerName = "orders/Billing";
            context.SchedulerName = target;
        });
        Assert.False(await context.ConfirmAsync(js, target, "Test", "Detail", "OK"));
        var revoked = new Confirm(() => options.ReadOnly = true);
        Assert.False(await context.ConfirmAsync(revoked, target, "Test", "Detail", "OK"));
    }

    private sealed class SampleJob : IJob
    {
        public ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    private static ServiceProvider CreateProvider(Access access, Action<SchedulerDashboardOptions>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddQuartz(q =>
        {
            q.ConfigureScheduler(s => s.InstanceName = $"operator-{Guid.NewGuid():N}");
            q.UseInMemoryStore();
        });
        services.AddSingleton<ISchedulerDashboardAccess>(access);
        services.AddQuartzSupervisorIntegration(configure);
        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("different-operator")]
    public async Task Queued_command_cannot_use_an_old_grant_or_change_operator(string? actor)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        var access = new Access();
        await using var services = CreateProvider(access);
        var scheduler = await services.GetRequiredService<ISchedulerFactory>().GetScheduler(ct);
        try
        {
            var name = scheduler.SchedulerName;
            var commands = services.GetRequiredService<ISchedulerDashboardCommands>();
            var gate = services.GetRequiredService<DashboardAudit>().MutationGate(name);
            var job = JobBuilder.Create<SampleJob>().WithIdentity("one").StoreDurably().Build();
            await scheduler.AddJob(job, new(), ct);
            await gate.WaitAsync(ct);
            Task<bool> request;
            try
            {
                request = commands.DeleteJobAsync(name, job.Key.Group, job.Key.Name, ct);
                Assert.False(request.IsCompleted);
                access.Actor = actor;
            }
            finally { gate.Release(); }
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => request);
            Assert.NotNull(await scheduler.GetJobDetail(job.Key, ct));
        }
        finally { await scheduler.Shutdown(false, CancellationToken.None); }
    }

    [Fact]
    public async Task Revocation_mid_batch_preserves_receipts_and_stops_before_the_remaining_writes()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        var access = new Access();
        var accepted = 0;
        await using var services = CreateProvider(access, options => options.AuditSink = (entry, _) =>
        {
            if (entry.Succeeded && ++accepted == 8) access.Actor = null;
            return ValueTask.CompletedTask;
        });
        var scheduler = await services.GetRequiredService<ISchedulerFactory>().GetScheduler(ct);
        try
        {
            var commands = services.GetRequiredService<ISchedulerDashboardCommands>();
            var keys = Enumerable.Range(1, 10).Select(i => new DashboardKey("batch", $"job-{i}")).ToArray();
            foreach (var key in keys)
                await scheduler.AddJob(JobBuilder.Create<SampleJob>().WithIdentity(key.Name, key.Group).StoreDurably().Build(), new(), ct);

            var results = await commands.BulkJobsAsync(scheduler.SchedulerName, keys, "delete", ct);
            Assert.Equal(10, results.Count);
            Assert.All(results.Take(8), item => Assert.True(item.Succeeded));
            Assert.Equal(CommandOutcome.Refused, results[8].Error);
            Assert.Equal(CommandOutcome.NotSent, results[9].Error);
            Assert.Equal(8, accepted);
            foreach (var key in keys.Skip(8))
                Assert.NotNull(await scheduler.GetJobDetail(new JobKey(key.Name, key.Group), ct));
        }
        finally { await scheduler.Shutdown(false, CancellationToken.None); }
    }

    [Fact]
    public async Task A_lost_response_is_not_a_rejection_and_exposes_no_private_exception_details()
    {
        Assert.Equal(CommandOutcome.Refused, CommandOutcome.Explain(new HttpRequestException("private", null, HttpStatusCode.Forbidden)));
        Assert.Equal(CommandOutcome.Unknown, CommandOutcome.Explain(new InvalidOperationException("private", new TimeoutException())));
        Assert.Equal(CommandOutcome.Unknown, CommandOutcome.Explain(new OperationCanceledException()));
        await using var services = CreateProvider(new Access());
        var audit = services.GetRequiredService<DashboardAudit>();
        await audit.Record("operator", "stock/Billing", "job.pause", "batch/job-1", false, new HttpRequestException("private"));
        var entry = Assert.Single(audit.Read("stock/Billing"));
        Assert.False(entry.Succeeded);
        Assert.Equal(CommandOutcome.Unconfirmed, entry.Error);
        Assert.Equal("unconfirmed", CommandOutcome.AuditStatus(entry));
        Assert.Empty(audit.Read("orders/Billing"));
    }
}
