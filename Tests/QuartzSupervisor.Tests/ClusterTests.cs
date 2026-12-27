using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Quartz;
using QuartzSupervisor.Integration;
using Xunit;

namespace QuartzSupervisor.Tests;

public sealed class ClusterTests
{
    // Database jobs explicitly supply one ephemeral engine. Ordinary dotnet test only needs SQLite.
    [Fact]
    public async Task Configured_servers_support_two_cluster_nodes_and_continued_execution_after_shutdown()
    {
        foreach (var sqlServer in new[] { false, true })
        {
            if (ArchiveTests.TestDatabase(sqlServer) is not { } address) continue;
            await RunClusterAsync(address, sqlServer);
        }
    }

    private static async Task RunClusterAsync(string address, bool sqlServer)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = limit.Token;
        var name = $"cluster-{Guid.NewGuid():N}";
        ServiceProvider Node(string id)
        {
            var services = new ServiceCollection();
            services.AddQuartz(q =>
            {
                q.ConfigureScheduler(s => { s.InstanceName = name; s.InstanceId = id; });
                q.UsePersistentStore(store =>
                {
                    if (sqlServer) store.UseSqlServer(SqlClientFactory.Instance, address);
                    else store.UsePostgres(NpgsqlFactory.Instance, address);
                    store.ProvisionSchema();
                    store.UseExecutionHistory();
                    store.UseClustering(o => o.CheckinInterval = TimeSpan.FromSeconds(2));
                });
            });
            services.AddQuartzSupervisorIntegration();
            return services.BuildServiceProvider();
        }

        await using var a = Node("node-a");
        await using var b = Node("node-b");
        var first = await a.GetRequiredService<ISchedulerFactory>().GetScheduler(ct);
        try
        {
            await first.Start(ct);
            var second = await b.GetRequiredService<ISchedulerFactory>().GetScheduler(ct);
            try
            {
                await second.Start(ct);
                var queries = b.GetRequiredService<ISchedulerDashboardQueries>();
                var commands = b.GetRequiredService<ISchedulerDashboardCommands>();
                Assert.NotSame(first, second);
                var details = await queries.GetSchedulerDetailsAsync(name, ct);
                Assert.True(details.Clustered);
                Assert.True(details.Persistent);
                Assert.Equal("node-b", details.InstanceId);
                while (details.Nodes.Count < 2)
                {
                    await Task.Delay(250, ct);
                    details = await queries.GetSchedulerDetailsAsync(name, ct);
                }
                Assert.Contains(details.Nodes, n => n.InstanceId == "node-a");
                Assert.Contains(details.Nodes, n => n.InstanceId == "node-b");
                var job = JobBuilder.Create<SchedulerDashboardPersistenceTests.RecordedJob>().WithIdentity("shared").StoreDurably().Build();
                await first.AddJob(job, new(), ct);
                Assert.NotNull(await queries.GetJobAsync(name, "DEFAULT", "shared", ct));
                await first.Shutdown(true, ct);
                await commands.TriggerJobAsync(name, "DEFAULT", "shared", ct);
                DashboardExecution? run = null;
                while (run is null)
                {
                    await Task.Delay(100, ct);
                    run = (await queries.GetHistoryAsync(name, new(), ct)).Page.Items.FirstOrDefault();
                }
                Assert.False(run.IsError);
                Assert.Equal("node-b", run.InstanceId);
                Assert.True(await commands.DeleteJobAsync(name, "DEFAULT", "shared", ct));
            }
            finally { await second.Shutdown(false, CancellationToken.None); }
        }
        finally { await first.Shutdown(false, CancellationToken.None); }
    }
}
