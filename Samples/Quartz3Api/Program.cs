using Microsoft.AspNetCore.Authentication;
using Quartz;
using QuartzSupervisor.Quartz3;

var builder = WebApplication.CreateBuilder(args);
var token = builder.Configuration["DemoToken"];
if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("Set DemoToken for the loopback sample.");
builder.WebHost.UseUrls($"http://127.0.0.1:{builder.Configuration.GetValue("Port", 5203)}");
builder.Services.AddAuthentication("Sample").AddScheme<AuthenticationSchemeOptions, SampleAuthentication>("Sample", _ => { });
builder.Services.AddAuthorization();

builder.Services.AddQuartz(q =>
{
    q.SchedulerName = "DefaultQuartzScheduler";
    q.UseInMemoryStore();
    q.AddJob<SampleJob>(job => job.WithIdentity("stock-sync", "warehouse")
        .WithDescription("Simulated inventory update").UsingJobData("PrivateValue", "never-export-this").StoreDurably());
    q.AddTrigger(trigger => trigger.WithIdentity("every-minute", "warehouse").ForJob(new JobKey("stock-sync", "warehouse"))
        .WithCronSchedule("0 * * * * ?"));
    q.AddJob<SampleJob>(job => job.WithIdentity("clean-up", "maintenance").StoreDurably());
    q.AddTrigger(trigger => trigger.WithIdentity("every-45s", "maintenance").ForJob(new JobKey("clean-up", "maintenance"))
        .WithSimpleSchedule(schedule => schedule.WithIntervalInSeconds(45).RepeatForever()));
});
builder.Services.AddQuartzHostedService();

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapQuartzSupervisorApi(allowControl: builder.Configuration.GetValue<bool>("AllowControl"));
app.Run();

public sealed class SampleJob : IJob
{
    public Task Execute(IJobExecutionContext context) => Task.Delay(TimeSpan.FromSeconds(3), context.CancellationToken);
}
