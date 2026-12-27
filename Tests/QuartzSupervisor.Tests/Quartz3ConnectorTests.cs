using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Quartz;
using QuartzSupervisor.Dashboard;
using QuartzSupervisor.Integration;
using Xunit;

namespace QuartzSupervisor.Tests;

public sealed class Quartz3ConnectorTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Dashboard_discovers_a_real_Quartz_3_process_and_enforces_connector_capabilities(bool control)
    {
        // Load the two versions of Quartz in separate processes and exercise the real HTTP boundary.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var ct = timeout.Token;
        var token = Guid.NewGuid().ToString("N");
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var dll = Path.GetFullPath($"../../../../../Samples/Quartz3Api/bin/{configuration}/net11.0/Quartz3Api.dll", AppContext.BaseDirectory);
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, WorkingDirectory = Path.GetDirectoryName(dll)! };
        start.ArgumentList.Add(dll);
        start.Environment["DemoToken"] = token;
        start.Environment["Port"] = "0";
        start.Environment["AllowControl"] = control.ToString();
        start.Environment["Logging__LogLevel__Microsoft.Hosting.Lifetime"] = "Information";
        using var server = Process.Start(start)!;
        try
        {
            string? address = null;
            while (await server.StandardOutput.ReadLineAsync(ct) is { } line)
            {
                const string marker = "Now listening on: ";
                if (!line.Contains(marker, StringComparison.Ordinal)) continue;
                address = line.Split(marker)[1].Trim() + "/quartz-api/";
                break;
            }
            Assert.NotNull(address);
            _ = server.StandardOutput.ReadToEndAsync(ct);
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("schedulers", ct)).StatusCode);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            const string name = "DefaultQuartzScheduler", key = "older/" + name;
            var raw = await client.GetStringAsync($"schedulers/{name}/snapshot", ct);
            Assert.DoesNotContain("never-export-this", raw);
            Assert.DoesNotContain("PrivateValue", raw);

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddQuartz(q => q.ConfigureScheduler(o => o.InstanceName = name));
            builder.Services.AddQuartzHostedService();
            builder.Services.AddHttpClient("older", http =>
            {
                http.BaseAddress = new Uri(address);
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            });
            builder.Services.AddQuartzSupervisorDashboard(o =>
            {
                o.RequireAuthentication = false;
                o.AllowAdministration();
                if (control) o.AddApi("older");
                else o.AddApi("older", null, name);
            });
            await using var hub = builder.Build();
            await hub.StartAsync(ct);
            await using var scope = hub.Services.CreateAsyncScope();
            var queries = scope.ServiceProvider.GetRequiredService<ISchedulerDashboardQueries>();
            var commands = scope.ServiceProvider.GetRequiredService<ISchedulerDashboardCommands>();
            Assert.Equal([name, key], (await queries.GetSchedulersAsync(ct)).Select(s => s.Name));
            var updates = scope.ServiceProvider.GetRequiredService<ISchedulerDashboardUpdates>();
            while (updates.GetFreshness(key).Mode != "remote") await Task.Delay(50, ct);
            var details = await queries.GetSchedulerDetailsAsync(key, ct);
            Assert.Equal("remote", details.Capabilities.LiveMode);
            Assert.StartsWith("3.", details.Version);
            Assert.Equal(control, details.Capabilities.CanOperate);
            Assert.False(details.Capabilities.CanAdminister);
            var overview = await queries.GetOverviewAsync(key, ct);
            Assert.Equal(2, overview.JobCount);
            Assert.Equal(2, overview.TriggerCount);
            Assert.Equal(2, (await queries.GetJobsAsync(key, null, 0, ct)).Items.Count);
            Assert.Single((await queries.GetTriggersAsync(key, "minute", 0, ct)).Items);
            Assert.NotNull(await queries.GetJobAsync(key, "warehouse", "stock-sync", ct));
            var trigger = await queries.GetTriggerAsync(key, "warehouse", "every-minute", ct);
            Assert.False(trigger!.Editable);
            Assert.Equal(10, trigger.NextFireTimes.Count);
            Assert.NotEmpty((await queries.GetTimelineAsync(key, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(2), null, ct)).Scheduled);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => commands.DeleteJobAsync(key, "warehouse", "stock-sync", ct));
            if (!control)
            {
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() => commands.StandbySchedulerAsync(key, ct));
                Assert.False((await client.PostAsync($"schedulers/{name}/commands", new StringContent("{}"), ct)).IsSuccessStatusCode);
                return;
            }

            await commands.StandbySchedulerAsync(key, ct);
            Assert.Equal("Standby", (await queries.GetOverviewAsync(key, ct)).Scheduler.Status);
            Assert.Equal("Running", (await queries.GetOverviewAsync(name, ct)).Scheduler.Status);
            await commands.StartSchedulerAsync(key, ct);
            await commands.PauseJobAsync(key, "warehouse", "stock-sync", ct);
            Assert.True((await queries.GetJobAsync(key, "warehouse", "stock-sync", ct))!.Summary.SchedulesPaused);
            await commands.ResumeTriggerAsync(key, "warehouse", "every-minute", ct);
            await commands.TriggerJobAsync(key, "warehouse", "stock-sync", ct);
            DashboardExecution? live;
            while ((live = (await queries.GetRunningAsync(key, ct)).FirstOrDefault(e => e.IsManualRun)) is null)
                await Task.Delay(100, ct);
            Assert.Equal(key, live.SchedulerName);
            while (!(await queries.GetHistoryAsync(key, new(), ct)).Page.Items.Any(r => r.Id == live.Id))
                await Task.Delay(100, ct);
            Assert.NotNull((await queries.GetExecutionAsync(key, live.Id, ct))!.CompletedUtc);
            Assert.Contains(await queries.GetLogsAsync(key, ct), item => item.Category == DashboardLogCategory.Execution && item.Target == "warehouse / stock-sync");
            Assert.Null(await queries.GetExecutionAsync(name, live.Id, ct));
        }
        finally
        {
            if (!server.HasExited) server.Kill(entireProcessTree: true);
            await server.WaitForExitAsync(CancellationToken.None);
        }
    }
}
