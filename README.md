<p align="center">
  <img src="Libraries/QuartzSupervisor.Dashboard/icon.png" width="80" height="80" alt="">
</p>

<h1 align="center">Quartz Supervisor</h1>

<p align="center">
  A live dashboard for Quartz.NET 3 and 4.<br>
  Embed it in ASP.NET Core or connect a local viewer to several APIs.
</p>

<p align="center">
  <a href="https://n8.lu/apps/quartz-supervisor/demo/?lang=en">Try it online</a> ·
  <a href="#try-it-locally">Run locally</a> ·
  <a href="#embed-beside-your-scheduler">Embed</a> ·
  <a href="#one-or-many-apis">Connect APIs</a> ·
  <a href="docs/configuration.md">Configure access &amp; logs</a>
</p>

<p align="center">
  <a href="https://github.com/nathan5580/QuartzSupervisor/actions/workflows/ci.yml"><img src="https://github.com/nathan5580/QuartzSupervisor/actions/workflows/ci.yml/badge.svg" alt="Build and browser tests"></a>
</p>

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/dashboard-dark.png">
  <img src="docs/images/dashboard-overview.png" alt="Operations scheduler with the next run, progress, failures and a live execution chart.">
</picture>

<p align="center">
  <a href="docs/images/dashboard-mobile.png">Mobile view</a> ·
  <a href="docs/images/dashboard-fleet.png">Multiple APIs</a> ·
  <a href="docs/images/dashboard-insights.png">Insights</a> ·
  <a href="docs/images/dashboard-schedule.png">Schedule editor</a> ·
  <a href="docs/images/live-execution-timeline.png">Timeline</a> ·
  <a href="docs/images/dashboard-logs.png">Log viewer</a>
</p>

Inspect a slow run, pause a schedule or switch between APIs. Changes arrive over SignalR. The dashboard ships its UI, fonts and browser runtime with the package.

Select **Insights** to compare run counts, success rates, p50, p95 and p99. Click an interval or a calendar cell to inspect its executions. Pick an environment or a set of schedulers on the multi-API dashboard. Save favorite jobs from their details and reopen them with Ctrl K or ⌘ K.

Choose workdays, a local time and an exclusion calendar in the [visual schedule editor](docs/display.md). See the next ten occurrences alongside the UTC offset and possible overlaps. Switch between English, French, German and Luxembourgish in display settings.

Add [incidents, webhooks, SQL history or OpenTelemetry](docs/monitoring.md) as needed. The basic installation requires no extra database or telemetry service.

[Changes and migration](CHANGELOG.md) · [Performance tests](docs/performance.md) · [Publishing guide](docs/publishing.md)

## Start here

[Open the interactive demo](https://n8.lu/apps/quartz-supervisor/demo/?lang=en). Select **orders**, choose **Failed**, then retry the invoice job. The browser simulates both services in your tab and discards changes on reload. You can also [run it offline](Samples/Browser/README.md) or view the [gallery](https://n8.lu/apps/quartz-supervisor/).

| Your setup | What to use |
| --- | --- |
| A .NET 11 or 10 web app with Quartz 4 | Install `QuartzSupervisor` and mount it in the existing host |
| Several services, including schedulers with the same name | Register one `AddApi` per service in a central ASP.NET Core host |
| A Quartz 3 service | Install only `QuartzSupervisor.Quartz3` there and connect from the central dashboard |
| A single operator on a workstation | Install [the CLI](docs/viewer.md) and run `quartz-supervisor --api https://orders.example/quartz-api` |
| A read-only Docker viewer | [Build the image](docs/viewer.md#docker) and publish its port to loopback |
| A first look without external services | Run `Samples/Embedded` on loopback |

The solution uses SDK **11.0.101**, Quartz.NET **4.10.1** and a separate Quartz **3.22.15** connector. The dashboard and integration packages target `net11.0` and `net10.0`. The connector targets `net8.0` and can run in newer ASP.NET Core processes.

### Try it locally

With the [command-line tool](docs/viewer.md) installed, run `quartz-supervisor --demo`. Open [127.0.0.1:5210](http://127.0.0.1:5210/). The four sample jobs live in memory. Use `--api orders=https://orders.example/quartz-api` to connect a real scheduler in read-only mode.

**Download a tested build.** Sign in to GitHub and open the latest successful [CI run on main](https://github.com/nathan5580/QuartzSupervisor/actions/workflows/ci.yml?query=branch%3Amain+is%3Asuccess). Under **Artifacts**, download **QuartzSupervisor-Demo.zip** and extract it. The [quick start](Samples/QuickStart/README.md) covers macOS, Linux and Windows. With the ASP.NET Core 11 runtime installed, run `dotnet QuartzSupervisor.Demo.dll demo` or `dotnet QuartzSupervisor.Demo.dll multi` from the extracted directory. The second command starts a Quartz 3 service, a Quartz 4 service and one local viewer.

**From source**, use the .NET 11 SDK.

```sh
dotnet run --project Samples/Embedded --no-launch-profile -- --environment Development --urls http://127.0.0.1:5000
```

Open [the demo](http://127.0.0.1:5000/quartz-supervisor/). It runs in-memory jobs, including a deliberate validation failure, a cancellable delay and a report with progress. Development enables anonymous controls. Restarting clears the sample.

### Install the local packages

Version `1.0.0-rc.1` is distributed as a local NuGet feed. Extract **QuartzSupervisor-NuGet** from the same [CI run](https://github.com/nathan5580/QuartzSupervisor/actions/workflows/ci.yml?query=branch%3Amain+is%3Asuccess) or build it with the [contributor commands](CONTRIBUTING.md). Keep the packages together in the feed and retain your usual upstream sources. From the consuming project, register the local directory once and add the dashboard.

```sh
dotnet nuget add source /absolute/path/to/packages --name quartz-supervisor-local
dotnet add package QuartzSupervisor --version 1.0.0-rc.1
```

`QuartzSupervisor.Integration` is pulled in automatically. Align any direct Quartz 4 references in your application with 4.10.1. A project reference to `Libraries/QuartzSupervisor.Dashboard/QuartzSupervisor.Dashboard.csproj` also works.

### Embed beside your scheduler

Keep your existing Quartz registration, hosted service, store, jobs and browser authentication. In `Program.cs`, register the dashboard before building the app and map it once after authentication and authorization.

```csharp
using QuartzSupervisor.Dashboard;

// Existing builder and service registrations
builder.Services.AddQuartzSupervisor();

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.UseQuartzSupervisor();

// Keep your own API routes here
app.Run();
```

Visit `/quartz-supervisor/`. The extension uses host sign-in and starts read-only. To grant operations and administration by role, use `builder.Services.AddQuartzSupervisor(o => o.UseRoles().AllowAdministration());` instead. See [access and logging](docs/configuration.md) for role names, claim policies, audit access and restrictions for individual APIs.

The helper registers antiforgery middleware, static asset endpoints and the dashboard. If the host already calls `UseAntiforgery()` and `MapStaticAssets()`, keep those calls and use `app.MapQuartzSupervisor()` instead of the helper. Existing MVC, Razor Pages and interactive component routes can coexist. For reverse proxies, put `UsePathBase` before routing and forward WebSockets, the application’s `/_framework` and `/_content` assets and the mounted dashboard path.

## One or many APIs

On an existing Quartz 4 scheduler host with `Quartz.AspNetCore` 4.10.1, enable the [official HTTP API](https://www.quartz-scheduler.net/documentation/quartz-4.x/packages/http-api.html). Use a service policy defined by that host.

```csharp
using Quartz;

builder.Services.AddQuartzExecutionHistory();
builder.Services.AddQuartzHttpApi();
builder.Services.AddAntiforgery();
// After Build and host authentication middleware
app.UseAntiforgery();
app.MapQuartzHttpApi("/quartz-api").RequireAuthorization("QuartzApi");
```

On a Quartz 3 host, install `QuartzSupervisor.Quartz3` version `1.0.0-rc.1`. Keep its existing Quartz service and authentication. The connector requires authentication and exposes read-only routes by default.

```csharp
using QuartzSupervisor.Quartz3;

app.MapQuartzSupervisorApi("/quartz-api", allowControl: false)
   .RequireAuthorization("QuartzApi");
```

On the central host, replace the registration in the embedding example with the following. Only the dashboard host needs the UI. A remote-only dashboard needs no local Quartz registration.

```csharp
builder.Services.AddHttpClient("orders", client =>
{
    client.BaseAddress = new Uri("https://orders.example/quartz-api/");
});
// Attach your existing service-authentication handler to the named client.

builder.Services.AddQuartzSupervisor(o =>
{
    o.Path = "/ops/quartz";
    o.Title = "Background work";
    o.ReadOnly = true;
    o.AddApi("orders");
    o.AddApi("warehouse", "https://warehouse.example/quartz-api");
    o.AddApi("finance", "https://finance.example/quartz-api", "Billing").ReadOnly = true;
});
```

The URL is the API base, including its route prefix. The dashboard discovers the scheduler list and chooses the native API or the 3.x connector. Aliases qualify links, search results, authorization resources and audit records. `orders/DefaultQuartzScheduler` and `warehouse/DefaultQuartzScheduler` remain independent. A gateway can expose `alias/target/scheduler`. Use the full `target/scheduler` when pinning a gateway entry. For a service exposing only selected scheduler routes, pin the exact names.

The local viewer can also connect directly. Keep credentials in the environment or a secret provider.

```sh
dotnet run --project Samples/Standalone --no-launch-profile -- --Api https://orders.example/quartz-api
```

Open [the local viewer](http://127.0.0.1:5210/). Use `Token` for one bearer credential. For multiple APIs set `Apis__orders__Url`, `Apis__orders__Token`, `Apis__warehouse__Url` and `Apis__warehouse__Token`. Tokens require HTTPS outside loopback. Run with `--help` for options. The viewer listens on loopback, has no sign-in page and starts read-only. `--AllowControl true` enables operations but keeps administration disabled. Use the embedded host for multiple users.

## Work with the dashboard

- **Overview** shows upcoming triggers, running work and failures. Toggle between volume and p95 over 5 minutes, 1 hour or 24 hours. Select a bar to open that interval.
- **Search** with ⌘ K or Ctrl K across visible schedulers, jobs and triggers. Use the arrow keys and Enter to open a result. Escape returns focus to the previous control.
- **Jobs and triggers** support paging, filters, individual and bulk controls. Approved job types accept typed parameters. Preview Once, Simple or Cron schedules with their time zones, exclusions and misfire policies before saving.
- **Timeline** shows observed durations, current runs and forecast markers. Expand a job to see triggers, switch to a list, follow the current time or inspect an execution. The list opens first on small screens.
- **Logs** can pause, filter by severity and category, search, and export the filtered events to JSON. Administrators can review the separate command audit under scheduler settings.

![Execution timeline with observed and projected work](docs/images/live-execution-timeline.png)

See [configuration and permissions](docs/configuration.md) for role policies, logging, API credentials, history, compatibility and operating limits. [Guided setup](docs/AI_SETUP_PROMPT.md) · [Contributing](CONTRIBUTING.md) · [Security](SECURITY.md) · [MIT license](LICENSE)
