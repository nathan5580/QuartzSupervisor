using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Quartz;
using QuartzSupervisor.Dashboard;
using QuartzSupervisor.Integration;
using Xunit;

namespace QuartzSupervisor.Tests;

public sealed class RemoteSchedulerDashboardTests
{
    [Fact]
    public async Task A_page_of_fifty_jobs_has_bounded_remote_reads_and_resource_policies_guard_direct_links()
    {
        await using var api = await StartRemoteApiAsync("default", 50, "key");
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var counter = new RequestCounter();
        Connect(builder, "eu", api, "key");
        builder.Services.AddHttpClient("eu").AddHttpMessageHandler(() => counter);
        Connect(builder, "us", api, "key");
        builder.Services.AddAuthorization(policies => policies.AddPolicy("Europe",
            policy => policy.RequireAssertion(c => Equals(c.Resource, "eu/default"))));
        builder.Services.AddQuartzSupervisorDashboard(o =>
        {
            o.RequireAuthentication = false;
            o.AllowAdministration();
            o.ViewPolicy = "Europe";
            o.AddApi("eu").Events = false;
            o.AddApi("us").Events = false;
        });
        await using var hub = builder.Build();
        await hub.StartAsync();
        await using var scope = hub.Services.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<ISchedulerDashboardQueries>();
        var ct = CancellationToken.None;
        Assert.Equal("eu/default", Assert.Single(await queries.GetSchedulersAsync(ct)).Name);
        var before = counter.Count;
        var jobs = await queries.GetJobsAsync("eu/default", null, 0, ct);
        Assert.Equal(50, jobs.Items.Count);
        Assert.InRange(counter.Count - before, 3, 5);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => queries.GetJobsAsync("us/default", null, 0, ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => queries.SearchAsync("us/default", "work", ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => queries.GetLogsAsync("us/default", ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => scope.ServiceProvider
            .GetRequiredService<ISchedulerDashboardCommands>().StandbySchedulerAsync("us/default", ct));
    }

    [Fact]
    public async Task Pinned_scheduler_survives_a_protected_collection_and_a_temporary_outage()
    {
        await using var api = await StartRemoteApiAsync("default", 1, "key");
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var filter = new RequestCounter { DenyCollection = true };
        Connect(builder, "private", api, "key");
        builder.Services.AddHttpClient("private").AddHttpMessageHandler(() => filter);
        builder.Services.AddQuartzSupervisorDashboard(o =>
        {
            o.RequireAuthentication = false;
            o.AllowAdministration();
            o.AddApi("private", null, "default").Events = false;
        });
        await using var hub = builder.Build();
        await hub.StartAsync();
        await using var scope = hub.Services.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<ISchedulerDashboardQueries>();
        var ct = CancellationToken.None;
        Assert.Equal("Running", Assert.Single(await queries.GetSchedulersAsync(ct)).Status);
        filter.Offline = true;
        var failed = Assert.Single(await queries.RefreshSchedulersAsync(ct));
        Assert.Equal("private/default", failed.Name);
        Assert.Equal("Unavailable", failed.Status);
        Assert.DoesNotContain("private-secret", failed.Issue);
        filter.Offline = false;
        Assert.Equal("Running", Assert.Single(await queries.RefreshSchedulersAsync(ct)).Status);
        Assert.Equal(1, (await queries.GetOverviewAsync("private/default", ct)).JobCount);
    }

    private sealed class RequestCounter : DelegatingHandler
    {
        internal int Count;
        internal bool DenyCollection;
        internal bool Offline;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Count);
            if (Offline) throw new HttpRequestException("private-secret");
            if (DenyCollection && request.RequestUri!.AbsolutePath.EndsWith("/schedulers", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden));
            return base.SendAsync(request, cancellationToken);
        }
    }

    [Fact]
    public async Task Dashboard_queries_controls_and_isolates_multiple_authenticated_remote_schedulers()
    {
        const string firstName = "remote-a";
        const string secondName = "remote-b";
        const string firstKey = "billing-key";
        const string secondKey = "reports-key";
        await using var firstApi = await StartRemoteApiAsync(firstName, jobCount: 1, firstKey);
        await using var secondApi = await StartRemoteApiAsync(secondName, jobCount: 2, secondKey);
        using var firstClient = firstApi.GetTestClient();
        using var secondClient = secondApi.GetTestClient();
        firstClient.BaseAddress = new Uri("http://localhost/quartz-api/");
        secondClient.BaseAddress = new Uri("http://localhost/quartz-api/");
        firstClient.DefaultRequestHeaders.Add("X-Api-Key", firstKey);
        secondClient.DefaultRequestHeaders.Add("X-Api-Key", secondKey);

        var hubBuilder = WebApplication.CreateBuilder();
        hubBuilder.WebHost.UseTestServer();
        hubBuilder.Services.AddQuartz(_ => { });
        hubBuilder.Services.AddQuartzHttpClient(firstName, _ => firstClient);
        hubBuilder.Services.AddQuartzHttpClient(secondName, _ => secondClient);
        hubBuilder.Services.AddQuartzSupervisorDashboard(options => { options.RequireAuthentication = false; options.AllowOperations(); });
        await using var hubApp = hubBuilder.Build();
        await hubApp.StartAsync();

        await using var scope = hubApp.Services.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<ISchedulerDashboardQueries>();
        var commands = scope.ServiceProvider.GetRequiredService<ISchedulerDashboardCommands>();
        var schedulers = await queries.GetSchedulersAsync(CancellationToken.None);

        Assert.Equal([firstName, secondName], schedulers.Select(scheduler => scheduler.Name));
        Assert.Equal(1, (await queries.GetOverviewAsync(firstName, CancellationToken.None)).JobCount);
        Assert.Equal(2, (await queries.GetOverviewAsync(secondName, CancellationToken.None)).JobCount);

        await commands.StandbySchedulerAsync(firstName, CancellationToken.None);
        Assert.Equal("Standby", (await queries.GetOverviewAsync(firstName, CancellationToken.None)).Scheduler.Status);
        Assert.Equal("Running", (await queries.GetOverviewAsync(secondName, CancellationToken.None)).Scheduler.Status);

        secondClient.DefaultRequestHeaders.Remove("X-Api-Key");
        secondClient.DefaultRequestHeaders.Add("X-Api-Key", firstKey);
        schedulers = await queries.GetSchedulersAsync(CancellationToken.None);

        Assert.Equal("Standby", schedulers[0].Status);
        Assert.Equal(secondName, schedulers[1].Name);
        Assert.Equal("Unavailable", schedulers[1].Status);
        Assert.Equal(1, (await queries.GetOverviewAsync(firstName, CancellationToken.None)).JobCount);
        secondClient.DefaultRequestHeaders.Remove("X-Api-Key");
        secondClient.DefaultRequestHeaders.Add("X-Api-Key", secondKey);
        await secondApi.StopAsync();
        schedulers = await queries.GetSchedulersAsync(CancellationToken.None);
        Assert.Equal("Unavailable", schedulers[1].Status);
        Assert.Equal(1, (await queries.GetOverviewAsync(firstName, CancellationToken.None)).JobCount);
    }

    [Fact]
    public async Task Dashboard_reads_and_controls_multiple_schedulers_through_one_named_api_client()
    {
        const string apiKey = "shared-key";
        await using var api = await StartMultiSchedulerApiAsync(apiKey);
        var apiServer = (TestServer)api.Services.GetRequiredService<IServer>();

        var hubBuilder = WebApplication.CreateBuilder();
        hubBuilder.WebHost.UseTestServer();
        hubBuilder.Services.AddQuartz(_ => { });
        hubBuilder.Services.AddHttpClient("shared-api", client =>
        {
            client.BaseAddress = new Uri("http://localhost/quartz-api/");
            client.DefaultRequestHeaders.Add("X-Api-Key", apiKey);
        }).ConfigurePrimaryHttpMessageHandler(apiServer.CreateHandler);
        hubBuilder.Services.AddQuartzSupervisorRemote("billing", "shared-api");
        hubBuilder.Services.AddQuartzSupervisorRemote("reports", "shared-api");
        hubBuilder.Services.AddQuartzSupervisorDashboard(options => { options.RequireAuthentication = false; options.AllowOperations(); });

        await using var hubApp = hubBuilder.Build();
        await hubApp.StartAsync();

        await using var scope = hubApp.Services.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<ISchedulerDashboardQueries>();
        var commands = scope.ServiceProvider.GetRequiredService<ISchedulerDashboardCommands>();
        var schedulers = await queries.GetSchedulersAsync(CancellationToken.None);

        Assert.Equal(["billing", "reports"], schedulers.Select(scheduler => scheduler.Name));
        Assert.Equal(1, (await queries.GetOverviewAsync("billing", CancellationToken.None)).JobCount);
        Assert.Equal(2, (await queries.GetOverviewAsync("reports", CancellationToken.None)).JobCount);

        await commands.StandbySchedulerAsync("billing", CancellationToken.None);

        Assert.Equal("Standby", (await queries.GetOverviewAsync("billing", CancellationToken.None)).Scheduler.Status);
        Assert.Equal("Running", (await queries.GetOverviewAsync("reports", CancellationToken.None)).Scheduler.Status);
    }

    [Fact]
    public async Task Remote_execution_history_and_event_stream_use_the_named_authenticated_client()
    {
        const string schedulerName = "remote-history";
        const string apiKey = "history-test-key";
        await using var api = await StartRemoteApiAsync(schedulerName, 1, apiKey, includeFailure: true);
        var server = (TestServer)api.Services.GetRequiredService<IServer>();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddQuartz(_ => { });
        builder.Services.AddHttpClient("remote-history-api", client =>
        {
            client.BaseAddress = new Uri("http://localhost/quartz-api/");
            client.DefaultRequestHeaders.Add("X-Api-Key", apiKey);
        }).ConfigurePrimaryHttpMessageHandler(server.CreateHandler);
        builder.Services.AddQuartzSupervisorRemote(schedulerName, "remote-history-api");
        builder.Services.AddQuartzSupervisorDashboard(options => { options.RequireAuthentication = false; options.AllowOperations(); });
        await using var hub = builder.Build();
        await hub.StartAsync();
        await using var scope = hub.Services.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<ISchedulerDashboardQueries>();
        var commands = scope.ServiceProvider.GetRequiredService<ISchedulerDashboardCommands>();
        var updates = hub.Services.GetRequiredService<ISchedulerDashboardUpdates>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await EventuallyAsync(() => Task.FromResult(updates.GetFreshness(schedulerName).Mode == "remote"), deadline.Token);
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(string name) { if (name == schedulerName) changed.TrySetResult(); }
        updates.Changed += OnChanged;
        try
        {
            // Execute through the remote server itself: this invalidation cannot come from dashboard commands.
            var scheduler = await api.Services.GetRequiredService<ISchedulerFactory>().GetScheduler(deadline.Token);
            await scheduler.TriggerJob(new JobKey("work-0", "jobs"), cancellationToken: deadline.Token);
            await EventuallyAsync(async () => (await queries.GetRunningAsync(schedulerName, deadline.Token)).Count > 0, deadline.Token);
            await changed.Task.WaitAsync(deadline.Token);
            await EventuallyAsync(async () =>
            {
                var history = await queries.GetHistoryAsync(schedulerName, new ExecutionFilter(), deadline.Token);
                return history.Available && history.Page.Items.Any(execution => execution.CompletedUtc is not null);
            }, deadline.Token);
            var first = (await queries.GetHistoryAsync(schedulerName, new ExecutionFilter(), deadline.Token)).Page.Items.Single();
            Assert.Equal("work-0", first.JobName);
            Assert.Equal(schedulerName, first.SchedulerName);
            Assert.False(first.IsError);
            Assert.NotNull(await queries.GetExecutionAsync(schedulerName, first.Id, deadline.Token));

            await commands.TriggerJobAsync(schedulerName, "jobs", "work-0", deadline.Token);
            await EventuallyAsync(async () => (await queries.GetHistoryAsync(schedulerName, new ExecutionFilter(), deadline.Token))
                .Page.Items.Count(execution => execution.CompletedUtc is not null) == 2, deadline.Token);
            var rows = (await queries.GetHistoryAsync(schedulerName, new ExecutionFilter(), deadline.Token)).Page.Items;
            Assert.Equal(2, rows.Select(execution => execution.Id).Distinct().Count());

            await commands.TriggerJobAsync(schedulerName, "jobs", "expected-failure", deadline.Token);
            await EventuallyAsync(async () => (await queries.GetHistoryAsync(schedulerName,
                new ExecutionFilter { FailedOnly = true }, deadline.Token)).Page.Items.Count == 1, deadline.Token);
            var failed = (await queries.GetHistoryAsync(schedulerName, new ExecutionFilter { FailedOnly = true }, deadline.Token)).Page.Items.Single();
            Assert.Equal("expected-failure", failed.JobName);
            Assert.True(failed.IsError);
            Assert.Null(failed.ErrorMessage); // Raw diagnostics require explicit host redaction.
        }
        finally { updates.Changed -= OnChanged; }
    }

    [Fact]
    public async Task Remote_only_dashboard_discovers_identically_named_targets_and_keeps_operations_history_and_audit_separate()
    {
        const string native = "DefaultQuartzScheduler";
        await using var a = await StartRemoteApiAsync(native, 1, "key-a");
        await using var b = await StartRemoteApiAsync(native, 2, "key-b");
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        Connect(builder, "eu", a, "key-a");
        Connect(builder, "us", b, "key-b");
        builder.Services.AddQuartzSupervisorDashboard(o =>
        {
            o.RequireAuthentication = false;
            o.AllowAdministration();
            o.AddApi("eu");
            o.AddApi("us");
        });
        await using var hub = builder.Build();
        hub.UseAntiforgery();
        hub.MapQuartzSupervisorDashboard();
        await hub.StartAsync();
        await using var scope = hub.Services.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<ISchedulerDashboardQueries>();
        var commands = scope.ServiceProvider.GetRequiredService<ISchedulerDashboardCommands>();
        var events = hub.Services.GetRequiredService<ISchedulerDashboardUpdates>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        const string eu = "eu/" + native, us = "us/" + native;
        var list = await queries.GetSchedulersAsync(ct);
        Assert.Equal([eu, us], list.Select(s => s.Name));
        Assert.All(list, s => Assert.Equal(native, s.NativeName));
        Assert.Equal(1, (await queries.GetOverviewAsync(eu, ct)).JobCount);
        Assert.Equal(2, (await queries.GetOverviewAsync(us, ct)).JobCount);
        Assert.True((await queries.GetSchedulerDetailsAsync(eu, ct)).Capabilities.Remote);
        await EventuallyAsync(() => Task.FromResult(events.GetFreshness(eu).Mode == "remote" && events.GetFreshness(us).Mode == "remote"), ct);

        await commands.TriggerJobAsync(eu, "jobs", "work-0", ct);
        await EventuallyAsync(async () => (await queries.GetRunningAsync(eu, ct)).Count != 0, ct);
        var live = Assert.Single(await queries.GetRunningAsync(eu, ct));
        Assert.Equal(eu, live.SchedulerName);
        await EventuallyAsync(async () => (await queries.GetHistoryAsync(eu, new(), ct)).Page.Items.Count != 0, ct);
        var done = Assert.Single((await queries.GetHistoryAsync(eu, new(), ct)).Page.Items);
        Assert.Equal(eu, done.SchedulerName);
        var now = DateTimeOffset.UtcNow;
        var stats = await queries.GetStatisticsAsync(eu, now.AddMinutes(-5), now, TimeSpan.FromMinutes(1), ct);
        Assert.NotNull(stats);
        Assert.Equal(1, Assert.Single(stats.Buckets).SucceededCount);
        var otherStats = await queries.GetStatisticsAsync(us, now.AddMinutes(-5), now, TimeSpan.FromMinutes(1), ct);
        Assert.NotNull(otherStats);
        Assert.Empty(otherStats.Buckets);
        Assert.Equal(done.Id, (await queries.GetExecutionAsync(eu, live.Id, ct))?.Id);
        Assert.Equal(done.Id, (await queries.GetExecutionAsync(eu, done.Id, ct))?.Id);
        Assert.Null(await queries.GetExecutionAsync(us, done.Id, ct));
        Assert.Empty((await queries.GetHistoryAsync(us, new(), ct)).Page.Items);
        Assert.NotNull((await queries.GetJobsAsync(eu, null, 0, ct)).Items.Single().LastCompletedUtc);
        Assert.Null((await queries.GetJobsAsync(us, "work-0", 0, ct)).Items.Single().LastCompletedUtc);
        await commands.StandbySchedulerAsync(us, ct);
        Assert.Equal("Standby", (await queries.GetOverviewAsync(us, ct)).Scheduler.Status);
        Assert.Equal("Running", (await queries.GetOverviewAsync(eu, ct)).Scheduler.Status);
        Assert.Equal("scheduler.standby", Assert.Single(await queries.GetAuditAsync(us, ct)).Action);
        Assert.Equal("job.run", Assert.Single(await queries.GetAuditAsync(eu, ct)).Action);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => commands.StandbySchedulerAsync(native, ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => commands.StandbySchedulerAsync("us/unknown", ct));
    }

    [Fact]
    public async Task Discovery_handles_multiple_schedulers_a_local_scheduler_and_offline_or_read_only_apis()
    {
        await using var api = await StartMultiSchedulerApiAsync("token");
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddQuartz(q => q.ConfigureScheduler(o => o.InstanceName = "billing"));
        builder.Services.AddQuartzHostedService();
        Connect(builder, "both", api, "token");
        Connect(builder, "invalid", api, "wrong");
        Connect(builder, "pin", api, "token");
        builder.Services.AddQuartzSupervisorDashboard(o =>
        {
            o.RequireAuthentication = false;
            o.AllowAdministration();
            o.AddApi("both").ReadOnly = true;
            o.AddApi("invalid");
            o.AddApi("pin", null, "reports").Events = false;
        });
        await using var hub = builder.Build();
        await hub.StartAsync();
        await using var scope = hub.Services.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<ISchedulerDashboardQueries>();
        var commands = scope.ServiceProvider.GetRequiredService<ISchedulerDashboardCommands>();
        var ct = CancellationToken.None;
        var list = await queries.RefreshSchedulersAsync(ct);
        Assert.Equal(["billing", "both/billing", "both/reports", "pin/reports", "invalid/"], list.Select(s => s.Name));
        Assert.Equal("Unavailable", list[^1].Status);
        Assert.True(list[^1].IsEndpoint);
        Assert.DoesNotContain("wrong", list[^1].Issue);
        Assert.Equal(0, (await queries.GetOverviewAsync("billing", ct)).JobCount);
        Assert.Equal(1, (await queries.GetOverviewAsync("both/billing", ct)).JobCount);
        Assert.False((await queries.GetSchedulerDetailsAsync("both/reports", ct)).Capabilities.CanOperate);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => commands.StandbySchedulerAsync("both/reports", ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => commands.BulkJobsAsync("both/billing", [new("jobs", "work-0")], "delete", ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => commands.StandbySchedulerAsync("pin/billing", ct));
        await commands.StandbySchedulerAsync("pin/reports", ct);
        Assert.Equal("Standby", (await queries.GetOverviewAsync("both/reports", ct)).Scheduler.Status);
        Assert.Equal("Running", (await queries.GetOverviewAsync("billing", ct)).Scheduler.Status);
    }

    [Fact]
    public void Api_aliases_and_addresses_are_validated_and_normalized()
    {
        var o = new QuartzSupervisorOptions();
        Assert.Equal(new Uri("https://example.test/ops/api/"), o.AddApi("one", "https://example.test/ops/api").BaseAddress);
        Assert.Throws<ArgumentException>(() => o.AddApi("ONE"));
        Assert.Throws<ArgumentException>(() => o.AddApi("broken/key"));
        Assert.Throws<ArgumentException>(() => o.AddApi("path", "file:///tmp/test"));
        Assert.Throws<ArgumentException>(() => o.AddApi("credentials", "https://name:key@example.org/quartz/"));
        Assert.Throws<ArgumentException>(() => o.AddApi("query", "https://example.org/quartz?token=key"));
        Assert.Throws<ArgumentException>(() => o.AddApi("two", null, ".."));
    }

    private static void Connect(WebApplicationBuilder builder, string alias, WebApplication api, string key) =>
        builder.Services.AddHttpClient(alias, client =>
        {
            client.BaseAddress = new Uri("http://localhost/quartz-api");
            client.DefaultRequestHeaders.Add("X-Api-Key", key);
        }).ConfigurePrimaryHttpMessageHandler(api.GetTestServer().CreateHandler);

    private static async Task EventuallyAsync(Func<Task<bool>> condition, CancellationToken cancellationToken)
    {
        while (!await condition())
            await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
    }

    private static async Task<WebApplication> StartMultiSchedulerApiAsync(string apiKey)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddQuartz("billing", quartz =>
        {
            quartz.UseInMemoryStore();
            quartz.AddJob<RemoteJob>(job => job.WithIdentity("work-0", "jobs").StoreDurably());
        });
        builder.Services.AddQuartz("reports", quartz =>
        {
            quartz.UseInMemoryStore();
            for (var index = 0; index < 2; index++)
            {
                var jobName = $"work-{index}";
                quartz.AddJob<RemoteJob>(job => job.WithIdentity(jobName, "jobs").StoreDurably());
            }
        });
        builder.Services.AddQuartzHttpApi();
        builder.Services.AddAntiforgery();
        builder.Services.AddQuartzHostedService(options => options.WaitForJobsToComplete = true);

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            if (!string.Equals(context.Request.Headers["X-Api-Key"], apiKey, StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            await next(context);
        });
        app.UseAntiforgery();
        app.MapQuartzHttpApi("/quartz-api").AllowAnonymous();
        await app.StartAsync();
        return app;
    }

    private static async Task<WebApplication> StartRemoteApiAsync(string schedulerName, int jobCount, string apiKey, bool includeFailure = false)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddQuartz(quartz =>
        {
            quartz.ConfigureScheduler(options => options.InstanceName = schedulerName);
            quartz.UseInMemoryStore();
            for (var index = 0; index < jobCount; index++)
            {
                var jobName = $"work-{index}";
                quartz.AddJob<RemoteJob>(job => job.WithIdentity(jobName, "jobs").StoreDurably());
            }
            if (includeFailure)
                quartz.AddJob<FailingRemoteJob>(job => job.WithIdentity("expected-failure", "jobs").StoreDurably());
        });
        builder.Services.AddQuartzHttpApi();
        builder.Services.AddAntiforgery();
        builder.Services.AddQuartzHostedService(options => options.WaitForJobsToComplete = true);

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            if (!string.Equals(context.Request.Headers["X-Api-Key"], apiKey, StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            await next(context);
        });
        app.UseAntiforgery();
        app.MapQuartzHttpApi("/quartz-api").AllowAnonymous();
        await app.StartAsync();
        return app;
    }

    private sealed class RemoteJob : IJob
    {
        public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken)
        {
            context.ReportProgress(25, "Remote test work");
            await Task.Delay(TimeSpan.FromMilliseconds(750), cancellationToken);
        }
    }

    private sealed class FailingRemoteJob : IJob
    {
        public ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken) =>
            throw new JobExecutionException("Expected remote test failure");
    }
}
