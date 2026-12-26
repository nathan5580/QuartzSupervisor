# Quartz Supervisor Integration

Use Quartz.NET queries, commands and change notifications in your own .NET 10 or 11 application. For the ready-made ASP.NET Core dashboard, install `QuartzSupervisor`. It brings this package in automatically.

## Use from a trusted host

Keep the application's Quartz registration. Add the integration services before building the host.

```csharp
using QuartzSupervisor.Integration;

builder.Services.AddQuartzSupervisorIntegration();
```

Resolve `ISchedulerDashboardQueries` in a scope. The service lists local schedulers and configured API targets.

```csharp
foreach (var scheduler in await queries.GetSchedulersAsync(ct))
{
    if (scheduler.IsEndpoint || scheduler.Issue is not null) continue;
    var state = await queries.GetOverviewAsync(scheduler.Name, ct);
    Console.WriteLine($"{scheduler.Name} · {state.JobCount} jobs");
}
```

The low-level integration trusts the caller by default. For any user-facing service, supply an `ISchedulerDashboardAccess` implementation before registering the integration or use the dashboard package and its ASP.NET Core policies. Keep API credentials in a server-side authentication handler.

[Project and samples](https://github.com/nathan5580/QuartzSupervisor) · [Configuration](https://github.com/nathan5580/QuartzSupervisor/blob/main/docs/configuration.md) · [Security](https://github.com/nathan5580/QuartzSupervisor/blob/main/SECURITY.md)
