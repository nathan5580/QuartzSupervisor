using Quartz;

internal static class ViewerDemo
{
    public static void Register(IServiceCollection services)
    {
        services.AddQuartz(q =>
        {
            q.ConfigureScheduler(s => s.InstanceName = "Playground");
            q.UseInMemoryStore();
            foreach (var (group, job, seconds, duration) in new[]
            {
                ("orders", "sync-orders", 12, 4),
                ("warehouse", "inventory", 25, 9),
                ("reports", "sales-summary", 45, 14),
                ("operations", "health-check", 8, 1)
            })
            {
                q.AddJob<PlaygroundJob>(j => j.WithIdentity(job, group).StoreDurably().UsingJobData("Seconds", duration));
                q.AddTrigger<PlaygroundJob>(t => t.WithIdentity(job + "-timer", group).ForJob(new JobKey(job, group))
                    .StartNow().WithSimpleSchedule(TimeSpan.FromSeconds(seconds)));
            }
        });
        services.AddQuartzHostedService();
    }

    [DisallowConcurrentExecution]
    public sealed class PlaygroundJob : IJob
    {
        public int Seconds { get; set; }
        public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken)
        {
            for (int i = 0; i < Seconds; i++)
            {
                context.ReportProgress(i * 100 / Seconds, "Demo");
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            }
        }
    }
}
