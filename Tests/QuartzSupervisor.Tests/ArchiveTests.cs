using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Quartz;
using QuartzSupervisor.Dashboard;
using QuartzSupervisor.Integration;
using QuartzSupervisor.OpenTelemetry;
using QuartzSupervisor.PostgreSql;
using QuartzSupervisor.Sqlite;
using QuartzSupervisor.SqlServer;
using Xunit;

namespace QuartzSupervisor.Tests;

public sealed class ArchiveTests
{
    internal static string? TestDatabase(bool sqlServer)
    {
        var connection = Environment.GetEnvironmentVariable(sqlServer ? "QS_TEST_SQLSERVER" : "QS_TEST_POSTGRES");
        if (string.IsNullOrWhiteSpace(connection)) return null;
        if (sqlServer)
        {
            var settings = new SqlConnectionStringBuilder(connection);
            Assert.Equal("quartz_supervisor_tests", settings.InitialCatalog);
            Assert.True(settings.DataSource.StartsWith("127.0.0.1,", StringComparison.Ordinal) || settings.DataSource == @"(localdb)\QSTest");
        }
        else
        {
            var settings = new NpgsqlConnectionStringBuilder(connection);
            Assert.Equal("quartz_supervisor_tests", settings.Database);
            Assert.True(settings.Host is "127.0.0.1" || settings.Host!.StartsWith("/tmp/qs-pg.", StringComparison.Ordinal));
        }
        return connection;
    }

    private sealed class FailedSink : IAlertDestination
    {
        public Task SendAsync(SupervisorAlert alert, CancellationToken cancellationToken) =>
            Task.FromException(new IOException("internal-test-destination"));
    }

    [Fact]
    public async Task Archive_drops_full_alert_queues_and_delivery_failures_have_separate_safe_counters()
    {
        var config = Options.Create(new SchedulerDashboardOptions
        {
            Telemetry = true,
            Alerts = new() { Enabled = true },
            Archive = new() { QueueCapacity = 1 }
        });
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = limit.Token;
        using var listener = new MeterListener();
        var received = new System.Collections.Concurrent.ConcurrentBag<(string Name, string Labels)>();
        listener.InstrumentPublished = (instrument, meter) =>
        {
            if (instrument.Meter.Name == SupervisorTelemetry.Name) meter.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((meter, value, tags, state) =>
            received.Add((meter.Name, string.Join(",", tags.ToArray().Select(t => $"{t.Key}={t.Value}")))));
        listener.Start();
        using var recorder = new SupervisorRecorder(config, NullLogger<SupervisorRecorder>.Instance, new StartingStore());
        var ledger = new AlertLedger(config, recorder, NullLogger<AlertLedger>.Instance);
        for (var i = 0; i < 257; i++) ledger.Availability("private-source-" + i, false, DateTimeOffset.UtcNow);
        Assert.Equal(256, recorder.Lost);
        Assert.Contains(received, r => r == ("quartz.supervisor.archive.dropped", ""));
        Assert.Contains(received, r => r == ("quartz.supervisor.notifications.overflow", ""));
        using var worker = new AlertDelivery(ledger, config, [new FailedSink()], NullLogger<AlertDelivery>.Instance);
        await worker.StartAsync(ct);
        while (!received.Any(r => r.Name == "quartz.supervisor.notifications.failed")) await Task.Delay(5, ct);
        await worker.StopAsync(ct);
        Assert.Contains(received, r => r == ("quartz.supervisor.notifications.failed", "channel=custom"));
        Assert.DoesNotContain(received, r => r.Labels.Contains("private-source") || r.Labels.Contains("internal-test"));
    }

    [Fact]
    public async Task Early_archive_readers_wait_for_one_initialization_and_can_cancel_independently()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = limit.Token;
        var store = new StartingStore();
        using var recorder = new SupervisorRecorder(Options.Create(new SchedulerDashboardOptions()), NullLogger<SupervisorRecorder>.Instance, store);
        await recorder.StartAsync(ct);
        await store.Started.Task.WaitAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var query = new ArchiveQuery("orders", RecordKind.Execution, now.AddMinutes(-1), now);
        var reads = Enumerable.Range(0, 20).Select(_ => recorder.ReadAsync(query, ct)).ToArray();
        try
        {
            Assert.All(reads, read => Assert.False(read.IsCompleted));
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var impatient = recorder.ReadAsync(query, cancel.Token);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => impatient);
            Assert.Equal(0, store.Reads);
        }
        finally { store.Ready.TrySetResult(); }
        await Task.WhenAll(reads).WaitAsync(ct);
        await recorder.StopAsync(ct);
        Assert.Equal(1, store.Attempts);
        Assert.Equal(20, store.Reads);
    }

    [Fact]
    public async Task A_failed_archive_initialization_can_be_retried()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var store = new StartingStore { FailFirst = true };
        store.Ready.SetResult();
        using var recorder = new SupervisorRecorder(Options.Create(new SchedulerDashboardOptions()), NullLogger<SupervisorRecorder>.Instance, store);
        var now = DateTimeOffset.UtcNow;
        var query = new ArchiveQuery("orders", RecordKind.Execution, now.AddMinutes(-1), now);
        await Assert.ThrowsAsync<IOException>(() => recorder.ReadAsync(query, limit.Token));
        Assert.Empty(await recorder.ReadAsync(query, limit.Token));
        Assert.Equal(2, store.Attempts);
        Assert.Equal(1, store.Reads);
    }

    private sealed class StartingStore : ISupervisorStore
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool FailFirst { get; init; }
        internal int Attempts, Reads;

        public async Task InitializeAsync(CancellationToken ct)
        {
            var attempt = Interlocked.Increment(ref Attempts);
            Started.TrySetResult();
            if (FailFirst && attempt == 1) throw new IOException("Storage unavailable");
            await Ready.Task.WaitAsync(ct);
        }

        public Task<IReadOnlyList<SupervisorRecord>> ReadAsync(ArchiveQuery query, CancellationToken ct)
        {
            Interlocked.Increment(ref Reads);
            return Task.FromResult<IReadOnlyList<SupervisorRecord>>([]);
        }

        public Task AppendAsync(IReadOnlyList<SupervisorRecord> records, CancellationToken ct) => Task.CompletedTask;
        public Task PruneAsync(DateTimeOffset olderThanUtc, CancellationToken ct) => Task.CompletedTask;
    }

    [Fact]
    public async Task Configured_databases_restart_deduplicate_filter_case_and_expire()
    {
        var file = Path.Combine(Path.GetTempPath(), $"qs-archive-{Guid.NewGuid():N}.sqlite");
        try
        {
            await Exercise(s => s.AddQuartzSupervisorSqlite($"Data Source={file};Pooling=False"));
            if (TestDatabase(false) is { } pg) await Exercise(s => s.AddQuartzSupervisorPostgreSql(pg));
            if (TestDatabase(true) is { } sql) await Exercise(s => s.AddQuartzSupervisorSqlServer(sql));
        }
        finally { File.Delete(file); }
    }

    private static async Task Exercise(Action<IServiceCollection> add)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var ct = limit.Token;
        var now = DateTimeOffset.UtcNow;
        var scheduler = "orders/Düsseldorf-" + Guid.NewGuid().ToString("N");
        var query = new ArchiveQuery(scheduler, RecordKind.Execution, now.AddDays(-10), now.AddMinutes(1));
        var run = new DashboardExecution("a", scheduler, "rapport 'rouge' 🧭", "opérations", now.AddSeconds(-1), now, false)
        { Log = "never-archive-private-body", ErrorMessage = "never-save-exceptions", ProgressMessage = "private" };
        var settings = Options.Create(new SchedulerDashboardOptions());
        var services = new ServiceCollection();
        add(services);
        await using (var first = services.BuildServiceProvider())
        {
            var store = first.GetRequiredService<ISupervisorStore>();
            using var recorder = new SupervisorRecorder(settings, NullLogger<SupervisorRecorder>.Instance, store);
            await recorder.StartAsync(ct);
            recorder.Execution(run);
            recorder.Execution(run);
            recorder.Execution(run with { Id = "b", StartedUtc = now.AddDays(-5) });
            recorder.Execution(run with { SchedulerName = scheduler.ToUpperInvariant() });
            recorder.Audit(new("a", now, "identity", scheduler, "start", "a", true, null));
            await recorder.StopAsync(ct);
        }
        var fresh = new ServiceCollection();
        add(fresh);
        await using var second = fresh.BuildServiceProvider();
        var reader = second.GetRequiredService<ISupervisorStore>();
        await reader.InitializeAsync(ct);
        var entries = await reader.ReadAsync(query, ct);
        Assert.Equal(["a", "b"], entries.Select(e => e.Id));
        var stored = entries[0].Execution!;
        Assert.Equal(run.JobName, stored.JobName);
        Assert.Null(stored.Log);
        Assert.Null(stored.ProgressMessage);
        Assert.Null(stored.ErrorMessage);
        Assert.Null(Assert.Single(await reader.ReadAsync(query with { Kind = RecordKind.Audit }, ct)).Actor);
        Assert.Single(await reader.ReadAsync(query with { Take = 1 }, ct));
        Assert.Single(await reader.ReadAsync(query with { Scheduler = scheduler.ToUpperInvariant() }, ct));
        await reader.PruneAsync(now.AddDays(-1), ct);
        Assert.Equal("a", Assert.Single(await reader.ReadAsync(query, ct)).Id);
    }

    [Fact]
    public async Task Monitoring_records_real_completed_runs_and_host_activity_with_no_secrets_in_tags()
    {
        var path = Path.Combine(Path.GetTempPath(), $"qs-watch-{Guid.NewGuid():N}.sqlite");
        var name = Guid.NewGuid().ToString("N");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = cts.Token;
        using var spans = new ActivityListener
        {
            ShouldListenTo = source => source.Name == SupervisorTelemetry.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            SampleUsingParentId = (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllData
        };
        var received = new System.Collections.Concurrent.ConcurrentBag<Activity>();
        spans.ActivityStopped = activity => received.Add(activity);
        ActivitySource.AddActivityListener(spans);
        using var meters = new MeterListener();
        meters.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == SupervisorTelemetry.Name) listener.EnableMeasurementEvents(instrument);
        };
        var count = 0;
        meters.SetMeasurementEventCallback<long>((meter, value, tags, state) =>
        {
            if (meter.Name == "quartz.supervisor.executions") Interlocked.Increment(ref count);
        });
        meters.Start();
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddQuartz(q =>
            {
                q.ConfigureScheduler(s => s.InstanceName = name);
                q.AddJob<SchedulerDashboardPersistenceTests.RecordedJob>(j => j.WithIdentity("private-job").StoreDurably());
            });
            builder.Services.AddQuartzHostedService();
            builder.Services.AddQuartzSupervisorSqlite($"Data Source={path};Pooling=False");
            builder.Services.AddQuartzSupervisorTelemetry();
            builder.Services.AddQuartzSupervisor(o =>
            {
                o.RequireAuthentication = false;
                o.AllowOperations();
                o.Management.Alerts.Interval = TimeSpan.FromSeconds(1);
            });
            await using var app = builder.Build();
            await app.StartAsync(ct);
            var scheduler = await app.Services.GetRequiredService<ISchedulerFactory>().GetScheduler(ct);
            while ((await scheduler.GetStatus(ct)).ToString() != "Running") await Task.Delay(50, ct);
            await using var scope = app.Services.CreateAsyncScope();
            var queries = scope.ServiceProvider.GetRequiredService<ISchedulerDashboardQueries>();
            var commands = scope.ServiceProvider.GetRequiredService<ISchedulerDashboardCommands>();
            await commands.TriggerJobAsync(name, "DEFAULT", "private-job", ct);
            IReadOnlyList<SupervisorRecord> records;
            do
            {
                await Task.Delay(100, ct);
                records = await queries.GetArchiveAsync(new(name, RecordKind.Execution, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow), ct);
            } while (records.Count == 0);
            Assert.Equal("private-job", Assert.Single(records).Execution!.JobName);
            Assert.True(count > 0);
            Assert.Contains(received, a => a.OperationName == "quartz.command");
            Assert.Contains(received, a => a.OperationName == "quartz.execution");
            Assert.DoesNotContain(received.SelectMany(a => a.Tags), tag => tag.Value == "private-job");
            await app.StopAsync(ct);
        }
        finally { File.Delete(path); }
    }
}
