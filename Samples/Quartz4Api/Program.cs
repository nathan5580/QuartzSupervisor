using Microsoft.AspNetCore.Authentication;
using Quartz;

var builder = WebApplication.CreateBuilder(args);
if (string.IsNullOrWhiteSpace(builder.Configuration["DemoToken"]))
    throw new InvalidOperationException("Set DemoToken for the loopback sample.");
builder.WebHost.UseUrls($"http://127.0.0.1:{builder.Configuration.GetValue("Port", 5204)}");
builder.Services.AddAuthentication("Sample").AddScheme<AuthenticationSchemeOptions, SampleAuthentication>("Sample", _ => { });
builder.Services.AddAuthorization();

builder.Services.AddQuartz(q =>
{
    q.ConfigureScheduler(s => s.InstanceName = "DefaultQuartzScheduler");
    q.UseInMemoryStore();
    q.AddJob<SampleJob>(job => job.WithIdentity("order-sync", "orders").StoreDurably());
    q.AddTrigger<SampleJob>(trigger => trigger.WithIdentity("every-30s", "orders")
        .ForJob(new JobKey("order-sync", "orders")).StartNow().WithSimpleSchedule(TimeSpan.FromSeconds(30)));
});
builder.Services.AddQuartzHostedService();
builder.Services.AddQuartzExecutionHistory();
builder.Services.AddQuartzHttpApi();
builder.Services.AddAntiforgery();

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();
app.MapQuartzHttpApi("/quartz-api").RequireAuthorization();
app.Run();

public sealed class SampleJob : IJob
{
    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken)
    {
        for (var i = 1; i <= 5; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            context.ReportProgress(i * 20);
        }
    }
}
