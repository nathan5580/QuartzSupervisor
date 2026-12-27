using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Quartz;
using QuartzSupervisor.Dashboard;
using QuartzSupervisor.Integration;

const string Name = "Load";
var serve = args.Contains("--serve");
var cache = !args.Contains("--no-cache");
int Number(string option, int fallback, int low, int high) =>
    Array.IndexOf(args, option) is var i && i >= 0 ? Math.Clamp(int.Parse(args[i + 1]), low, high) : fallback;
int jobCount = Number("--jobs", 10000, 50, 50000);
int perJob = Number("--triggers", 5, 1, 10);
int iterations = Number("--iterations", 12, 3, 100);
using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(10));
var ct = limit.Token;

var builder = WebApplication.CreateBuilder();
builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
builder.WebHost.UseStaticWebAssets();
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(o => o.SingleLine = true);
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.AddQuartz(q =>
{
    q.ConfigureScheduler(s => s.InstanceName = Name);
    q.UseInMemoryStore();
});
if (serve)
{
    builder.Services.AddQuartzSupervisor(o =>
    {
        o.RequireAuthentication = false;
        o.AllowOperations();
    });
    builder.Services.Configure<CircuitOptions>(o => o.DisconnectedCircuitRetentionPeriod = TimeSpan.FromSeconds(5));
    builder.Services.AddSingleton<Connections>();
    builder.Services.AddSingleton<CircuitHandler>(sp => sp.GetRequiredService<Connections>());
}
else builder.Services.AddQuartzSupervisorIntegration();
if (!cache) builder.Services.Configure<SchedulerDashboardOptions>(o => o.InventoryCacheDuration = TimeSpan.Zero);

await using var app = builder.Build();
var scheduler = await app.Services.GetRequiredService<ISchedulerFactory>().GetScheduler(ct);
var seed = Stopwatch.StartNew();
var first = DateTimeOffset.UtcNow.AddDays(1);
for (int start = 0; start < jobCount; start += 250)
{
    var part = new Dictionary<IJobDetail, IReadOnlyCollection<ITrigger>>();
    for (int i = start; i < Math.Min(jobCount, start + 250); i++)
    {
        var job = JobBuilder.Create<MeasuredJob>().WithIdentity($"job-{i:D6}", "batch").Build();
        part[job] = Enumerable.Range(0, perJob).Select(j => TriggerBuilder.Create()
            .WithIdentity($"tick-{i:D6}-{j}", "batch").ForJob(job.Key)
            // Dates in reverse key order put the soonest firing on the last page.
            .StartAt(first.AddSeconds((jobCount - i - 1) * perJob + j))
            .WithSimpleSchedule(TimeSpan.FromDays(7)).Build()).ToArray();
    }
    await scheduler.ScheduleJobs(part, new(), ct);
}
seed.Stop();
await scheduler.Start(ct);
try
{
    if (serve)
    {
        app.Use(async (http, next) =>
        {
            if (http.Connection.RemoteIpAddress is not { } address || !IPAddress.IsLoopback(address)
                || http.Request.Host.Host != "127.0.0.1" || http.Request.Host.Port != http.Connection.LocalPort
                || http.Request.Headers.Origin is { Count: > 0 } origin && origin != $"http://{http.Request.Host}")
            {
                http.Response.StatusCode = 403;
                return;
            }
            await next();
        });
        app.UseQuartzSupervisor();
        app.MapGet("/", () => Results.Content("<!doctype html><title>Isolated circuit test</title><body></body>", "text/html"));
        app.MapGet("/counts", (Connections c) => Results.Ok(new { c.Up, c.Open, managed = GC.GetTotalMemory(false), rss = Environment.WorkingSet }));
        await app.StartAsync(ct);
        Console.WriteLine("Benchmark URL " + app.Urls.Single());
        await app.WaitForShutdownAsync(ct);
    }
    else
    {
        await using var scope = app.Services.CreateAsyncScope();
        var query = scope.ServiceProvider.GetRequiredService<ISchedulerDashboardQueries>();
        static void Check(bool success) { if (!success) throw new InvalidOperationException("The generated scheduler and dashboard disagree."); }
        async Task Overview()
        {
            var result = await query.GetOverviewAsync(Name, ct);
            Check(result.JobCount == jobCount && result.TriggerCount == jobCount * perJob);
            Check(result.UpcomingTriggers.Count == 5 && result.UpcomingTriggers[0].JobName == $"job-{jobCount - 1:D6}");
        }
        async Task Jobs()
        {
            var page = await query.GetJobsAsync(Name, null, 0, ct);
            Check(page.Items.Count == 50 && page.Items.All(j => j.TriggerCount == perJob));
        }
        async Task Triggers()
        {
            var page = await query.GetTriggersAsync(Name, null, jobCount * perJob - 50, ct);
            Check(page.Items.Count == 50 && !page.HasMore && page.Items[^1].JobName == $"job-{jobCount - 1:D6}");
        }
        async Task Search()
        {
            var result = await query.SearchAsync(Name, $"job-{jobCount - 1:D6}", ct);
            Check(result.Any(job => job.Name == $"job-{jobCount - 1:D6}"));
        }
        async Task<object> Profile(Func<Task> action, int count)
        {
            var cold = Stopwatch.StartNew();
            await action();
            cold.Stop();
            var bytes = GC.GetTotalAllocatedBytes(true);
            var samples = new List<double>(count);
            for (int i = 0; i < count; i++)
            {
                var timer = Stopwatch.StartNew();
                await action();
                samples.Add(timer.Elapsed.TotalMilliseconds);
            }
            long allocated = (GC.GetTotalAllocatedBytes(true) - bytes) / count;
            samples.Sort();
            return new
            {
                firstMs = Math.Round(cold.Elapsed.TotalMilliseconds, 3),
                p50Ms = Math.Round(samples[(count - 1) / 2], 3),
                p95Ms = Math.Round(samples[(int)Math.Ceiling(count * .95) - 1], 3),
                allocatedBytesPerCall = allocated
            };
        }
        var result = new
        {
            jobCount,
            triggerCount = jobCount * perJob,
            iterations,
            cache,
            setupMs = seed.ElapsedMilliseconds,
            overview = await Profile(Overview, iterations),
            jobs = await Profile(Jobs, iterations),
            triggers = await Profile(Triggers, iterations),
            search = await Profile(Search, iterations),
            retainedBytes = GC.GetTotalMemory(true)
        };
        Console.WriteLine(JsonSerializer.Serialize(result));
    }
}
finally { await scheduler.Shutdown(false, CancellationToken.None); }

internal sealed class MeasuredJob : IJob
{
    public ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
}

internal sealed class Connections : CircuitHandler
{
    private int _up, _open;
    public int Up => Volatile.Read(ref _up);
    public int Open => Volatile.Read(ref _open);
    public override Task OnCircuitOpenedAsync(Circuit circuit, CancellationToken cancellationToken) { Interlocked.Increment(ref _open); return Task.CompletedTask; }
    public override Task OnConnectionUpAsync(Circuit circuit, CancellationToken cancellationToken) { Interlocked.Increment(ref _up); return Task.CompletedTask; }
    public override Task OnConnectionDownAsync(Circuit circuit, CancellationToken cancellationToken) { Interlocked.Decrement(ref _up); return Task.CompletedTask; }
    public override Task OnCircuitClosedAsync(Circuit circuit, CancellationToken cancellationToken) { Interlocked.Decrement(ref _open); return Task.CompletedTask; }
}
