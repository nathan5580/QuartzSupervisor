# Quartz Supervisor for Quartz.NET 3

Connect a Quartz 3 scheduler to the Quartz Supervisor dashboard without upgrading that service to Quartz 4. This connector targets ASP.NET Core 8 or later and supports Quartz 3.18.1 through the 3.x line.

## Expose the connector

Use the existing Quartz registration and authentication on the Quartz 3 host. Define the `QuartzApi` authorization policy for the service identity that the dashboard uses.

```csharp
using QuartzSupervisor.Quartz3;

app.UseAuthentication();
app.UseAuthorization();
app.MapQuartzSupervisorApi("/quartz-api", allowControl: false)
   .RequireAuthorization("QuartzApi");
```

The connector is authenticated and read-only by default. Enabling control allows the authorized service to start or pause scheduling, run jobs, pause or resume jobs and triggers, reset errors and request cancellation. Keep administration on the scheduler host.

## Connect the dashboard

On a separate ASP.NET Core 10 or 11 host, install `QuartzSupervisor`, configure service credentials on the named client, and register the API alias with the dashboard.

```csharp
builder.Services.AddQuartzSupervisorDashboard(o =>
{
    o.ReadOnly = true;
    o.AddApi("orders", "https://orders.example/quartz-api");
});
```

The connector keeps the latest 500 completions observed per scheduler in memory. Restarting clears that history. It exposes live changes as server-sent events and leaves job data maps and raw diagnostics on the Quartz 3 host.

[Connector sample](https://github.com/nathan5580/QuartzSupervisor/tree/main/Samples/Quartz3Api) · [Dashboard setup](https://github.com/nathan5580/QuartzSupervisor#one-or-many-apis) · [Compatibility and permissions](https://github.com/nathan5580/QuartzSupervisor/blob/main/docs/configuration.md)
