using Quartz;
using QuartzSupervisor.Dashboard;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddQuartz(q =>
{
    q.ConfigureScheduler(s => s.InstanceName = "Consumer");
    q.AddJob<SampleJob>(j => j.WithIdentity("sample").StoreDurably());
    q.AddTrigger<SampleJob>(t => t.WithIdentity("regular").ForJob(new JobKey("sample")).StartNow()
        .WithSimpleSchedule(TimeSpan.FromSeconds(15)));
});
builder.Services.AddQuartzHostedService();
builder.Services.AddQuartzSupervisor(o =>
{
    o.Path = "/admin/schedules";
    o.RequireAuthentication = false;
    o.AllowOperations();
});

var app = builder.Build();
app.UsePathBase("/acme");
app.UseRouting();
app.UseQuartzSupervisor();
app.MapGet("/ping", () => "pong");
app.Run();

internal sealed class SampleJob : IJob
{
    public async ValueTask Execute(IJobExecutionContext ctx, CancellationToken ct) =>
        await Task.Delay(TimeSpan.FromSeconds(1), ct);
}
