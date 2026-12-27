# Quartz Supervisor

A live dashboard for Quartz.NET jobs, triggers, execution history and logs. Embed it in an ASP.NET Core 10 or 11 application, connect one or more remote Quartz APIs, or use both together. The UI, fonts and SignalR client are included.

![Quartz Supervisor dashboard](https://raw.githubusercontent.com/nathan5580/QuartzSupervisor/main/docs/images/dashboard-overview.png)

[Try the browser demo](https://n8.lu/apps/quartz-supervisor/demo/?lang=en) with simulated jobs or [download the .NET examples](https://github.com/nathan5580/QuartzSupervisor#try-it-locally). The dashboard includes English, French, German and Luxembourgish. See [charts, history and optional alerts](https://github.com/nathan5580/QuartzSupervisor/blob/main/docs/monitoring.md).

## Add it to an application with Quartz 4

Keep the existing Quartz registration, hosted service and authentication. This example starts read-only.

```csharp
using QuartzSupervisor.Dashboard;

builder.Services.AddQuartzSupervisor();

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.UseQuartzSupervisor();
app.Run();
```

Open `/quartz-supervisor/`. Authentication is required by default. Configure operation and administration policies before enabling writes. If the application already maps static assets and uses antiforgery, call `app.MapQuartzSupervisor()` in place of the helper.

## Connect several APIs

Use the following registration in a central ASP.NET Core host. Each alias can use a separate named HTTP client for its service credentials.

```csharp
builder.Services.AddQuartzSupervisor(o =>
{
    o.Path = "/ops/quartz";
    o.ReadOnly = true;
    o.AddApi("orders", "https://orders.example/quartz-api");
    o.AddApi("warehouse", "https://warehouse.example/quartz-api");
});
```

Use the native Quartz 4 HTTP API or install `QuartzSupervisor.Quartz3` on a compatible Quartz 3 host. `QuartzSupervisor.Integration` is pulled in automatically.

[Samples and installation](https://github.com/nathan5580/QuartzSupervisor#start-here) · [Policies, logging and compatibility](https://github.com/nathan5580/QuartzSupervisor/blob/main/docs/configuration.md) · [Security](https://github.com/nathan5580/QuartzSupervisor/blob/main/SECURITY.md)

## Optional features

[Configure browser sign-in and roles](https://github.com/nathan5580/QuartzSupervisor/blob/main/docs/authentication.md) · [Customize appearance and schedules](https://github.com/nathan5580/QuartzSupervisor/blob/main/docs/display.md) · [Add alerts, SQL history and OpenTelemetry](https://github.com/nathan5580/QuartzSupervisor/blob/main/docs/monitoring.md)
