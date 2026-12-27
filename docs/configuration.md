# Host configuration

[Quick start](../README.md) · [Sign-in recipes](authentication.md) · [Branding and language](display.md) · [Alerts, storage and telemetry](monitoring.md) · [Security](../SECURITY.md) · [Runnable examples](../Samples/)

## Two lines for an authenticated host

Call `builder.Services.AddQuartzSupervisor();` before building the app and `app.UseQuartzSupervisor();` after authentication and authorization. The mounted path defaults to `/quartz-supervisor/`. For a host that already maps assets and uses antiforgery, use `app.MapQuartzSupervisor();` instead. The longer method names from 0.2 remain available.

```csharp
builder.Services.AddQuartzSupervisor(o =>
{
    o.UseRoles().AllowAdministration();
    o.AddApi("orders", "https://orders.example/quartz-api").Environment = "Production";
    o.AddApi("stock", "https://stock.example/quartz-api").ReadOnly = true;
});
```

`UseRoles()` restricts access to `viewer`, `operator`, `administrator` and `auditor`. All can inspect jobs. Operators can run and pause them. Administrators can also change definitions. Operators, administrators and auditors can inspect logs. Administrators and auditors can inspect command audit entries. Role checks and any additional configured policies both apply. Role names can be supplied as arguments or in `Roles`. The role profile alone leaves writes off.

When `AllowAdministration("QuartzAdmin")` is the only write policy, it also guards operational commands. To grant narrower rights to operators, configure the role preset or an explicit operations policy that also includes administrators.

Use `AllowOperations("QuartzOps")` for operations only. Add `AllowAdministration("QuartzAdmin")` to allow changes to definitions. Both grants still require the appropriate policies and API permissions. Use `UseAuthorization("QuartzTeam")` for the overall access policy. `UseLiveUpdates(false)` switches the dashboard to periodic snapshots. `UseExecutionHistory(o => o.MaxEntriesPerScheduler = 2000)` configures the local Quartz history store.

## Give each operator the controls they need

Use your existing browser authentication and the ordinary ASP.NET Core policy system. The following example assumes a cookie scheme named `Cookies`. Substitute the host’s existing scheme or omit `AuthenticationSchemes` to use its default.

```csharp
using QuartzSupervisor.Dashboard;

builder.Services.AddAuthorization(policies =>
{
    policies.AddPolicy("QuartzTeam", p => p.RequireRole("viewer", "operator", "admin"));
    policies.AddPolicy("QuartzOps", p => p.RequireRole("operator", "admin"));
    policies.AddPolicy("QuartzAdmin", p => p.RequireRole("admin"));
    policies.AddPolicy("QuartzLogs", p => p.RequireClaim("quartz-logs", "read"));
});

builder.Services.AddQuartzSupervisor(builder.Configuration.GetSection("Dashboard"));
```

A corresponding `appsettings.json` section can configure the UI and one or more services. Remove `Apis` for local Quartz only. Configure the remote service credentials separately.

```json
{
  "Dashboard": {
    "Path": "/ops/quartz",
    "Title": "Operations",
    "RequireAuthentication": true,
    "AuthenticationSchemes": ["Cookies"],
    "AccessPolicy": "QuartzTeam",
    "OperatePolicy": "QuartzOps",
    "AdministerPolicy": "QuartzAdmin",
    "LogsPolicy": "QuartzLogs",
    "ReadOnly": false,
    "AdministrationEnabled": true,
    "PageSize": 50,
    "MaxTimelineItems": 1000,
    "AuditCapacity": 500,
    "Apis": {
      "orders": { "Url": "https://orders.example/quartz-api", "Schedulers": ["Billing"] },
      "stock": { "Url": "https://stock.example/quartz-api", "ReadOnly": true, "Events": false }
    },
    "Logs": {
      "Enabled": true,
      "MinimumLevel": "Information",
      "Retention": "1.00:00:00",
      "Capacity": 1000,
      "Executions": true,
      "Commands": true,
      "SchedulerEvents": true,
      "Connections": true,
      "IncludeTargetNames": true,
      "WriteToLogger": false
    }
  }
}
```

Use the usual double underscores for environment keys such as `Dashboard__Logs__MinimumLevel=Warning`. Settings are read during registration. Restart the host after configuration changes. The registration also accepts a callback after the configuration section, for catalog entries, audit sinks or deliberate overrides.

| Setting | Server-side effect |
| --- | --- |
| `RequireAuthentication` | Defaults to true. A browser session belongs to the host. A service bearer token alone cannot sign in the human user. |
| `AuthenticationSchemes` | Registered scheme names used for dashboard endpoints. Leave empty to use the host default. |
| `AccessPolicy` | Gates pages and the mounted SignalR connection. Rechecked during operations. |
| `ViewPolicy` | Filters allowed schedulers and protects every query and action. The authorization resource is a string such as `orders/Billing` or a local scheduler name. |
| `OperatePolicy` | Requires view access. Allows start, standby, manual run, pause, resume, trigger error reset and node-local cancellation requests. |
| `AdministerPolicy` | Also requires operate access. Allows creating and deleting jobs, changing trigger and calendar definitions, and viewing command audit entries. |
| `LogsPolicy` | Gates the event journal and export independently of administration. Requires view access. |
| `AdministrationEnabled` | Defaults to false. Required for creation, editing and deletion. |
| `AuditPolicy` | Independent read access to command history. By default administrators can view it when administration is enabled. |
| `ReadOnly` | Defaults to true. Blocks all writes, including bulk commands. Either the global flag or the API flag is enough. |

An omitted policy adds no role restriction. Map-level `RequireAuthorization` policies still apply. Use `ViewPolicy` for resource-aware scheduler restrictions. A global endpoint policy must also work during HTTP and SignalR authorization. The host owns session renewal, logout and revalidation of long-lived circuits. Known expired identities are rejected.

A host without sign-in may explicitly set `RequireAuthentication = false` for an isolated local viewer. Also set `ReadOnly = true` unless anonymous management is intentional. Keep external users away from anonymous controls. The development sample’s role header and temporary cookie are test fixtures.

## Connect a service identity

Use one server-side client per endpoint and credential set. Supply a named client for token renewal, mTLS or a custom transport. Its base address must point to the Quartz API route.

```csharp
builder.Services.AddHttpClient("orders", client =>
{
    client.BaseAddress = new Uri("https://orders.example/quartz-api/");
})
.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    AllowAutoRedirect = false,
    UseCookies = false
});
// Add the host's DelegatingHandler here for short-lived service tokens.

builder.Services.AddQuartzSupervisor(o =>
{
    o.AddApi("orders");
    o.ReadOnly = true;
});
```

For a URL configured in `Dashboard:Apis:orders:Url`, the client name is `QuartzSupervisor:orders`. Register its header factory or handler on that client. For a fixed token from your server-side secret provider the registration can be as short as the following.

```csharp
builder.Services.AddHttpClient("QuartzSupervisor:orders", client =>
{
    var token = builder.Configuration["Secrets:OrdersToken"]
        ?? throw new InvalidOperationException("Missing orders credential.");
    client.DefaultRequestHeaders.Authorization =
        new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
});
```

The same client is used for discovery, queries, commands and server-sent events. Keep service authentication separate from human authorization. Use HTTPS and a narrowly scoped service credential. Avoid implicit cookie forwarding. Use a delegating handler for credentials that change during a circuit. The extension never reads tokens from a URL.

The compatibility helper `AddQuartzSupervisorRemote(schedulerName, httpClientName)` still registers a keyed Quartz client. Use `AddApi` for discovery and when independent hosts reuse a scheduler name. A configured API alias can contain ASCII letters, digits, dots, underscores or hyphens. The alias forms the first part of the scheduler resource name. Local scheduler names must not overlap these prefixes.

## Choose a target

| Capability | Quartz 4 local or native HTTP | Quartz 3 connector |
| --- | --- | --- |
| Dashboard and search | Jobs, triggers, running work, calendar and node details exposed by the service | Jobs, triggers, local node and calendar names |
| History | Native execution store with the service’s retention | Latest 500 completions observed per scheduler on that node, starting at first observation |
| Live updates | Local listeners or remote SSE, then SignalR | SSE for job changes and connector commands, then SignalR |
| Operations | Subject to dashboard and service permissions | Explicit `allowControl: true` on the connector and dashboard permissions, with no parameter overrides |
| Administration | Approved job creation, scheduled trigger editing, calendar editing and deletions as permitted | Disabled |

For the dashboard host, use Quartz 4.10.1. The mixed-service browser test also exercises a separate 4.3.0 HTTP server and a 3.18.1 connector host. The connector package accepts Quartz 3.18.1 through the 3.x line. The default 3.x sample uses 3.22.15. Other releases and custom stores may differ in capabilities.

The 3.x host only references `QuartzSupervisor.Quartz3`. It serves a separate authenticated HTTP contract under `MapQuartzSupervisorApi`. Its snapshot enumerates job and trigger metadata and omits job data maps and raw diagnostics. Callers with access to the connector can see its scheduler list. Give access only to trusted service identities. For an existing 3.x fleet, deploy the connector in each host you need to observe.

The central host supports the Quartz 4 HTTP protocol and the included 3.x connector. A custom REST route, a legacy remoting transport or a raw Quartz database needs its own integration. An isolated worker can expose an authenticated ASP.NET Core endpoint beside its scheduler. Keep storage and migration ownership with that worker.

## Live activity and history

Interactive server components deliver changes over the built-in SignalR circuit at `<mount>/_blazor`. Local listeners and remote SSE streams are shared across operators. A remote interruption changes the badge to polling. History is re-read on reconnection because the event stream offers no replay. Set `Events = false` on an API for periodic snapshots only. Route each circuit consistently through a proxy and support WebSockets. Avoid proxy buffering for server-side SSE.

The activity graph buckets executions by UTC start time. It includes running counts and computes durations only for finished runs. Small windows use the observed runs directly. When a full history page falls within the window, the dashboard requests native aggregate statistics. The metric then reads **peak p95**, the highest per-bucket 95th percentile. A store without aggregate support falls back to up to 1,000 records, also capped by the timeline limit. Truncated results show a hint. Retention always limits what Quartz can report.

On narrow screens the chart groups adjacent columns so each interval remains easy to select. It recomputes p95 from the underlying durations when available. With native aggregates, it keeps the peak p95 of the grouped intervals. Resizing reuses the loaded data. Select a column to open its UTC range in the timeline.

Configure history on the scheduler-owning host, for example with the following.

```csharp
builder.Services.AddQuartzExecutionHistory(o =>
{
    o.Retention = TimeSpan.FromDays(1);
    o.MaxEntriesPerScheduler = 2000;
});
```

Memory history clears on restart. For persistent Quartz history enable `store.UseExecutionHistory()` in your existing store configuration and apply the matching Quartz migrations. The dashboard provisions no database. Node visibility and cancellation depend on the connected scheduler. A cancellation request is cooperative and cannot undo completed work. Standby affects future scheduling while active work continues.

Inventory pages accept 1–200 rows. The timeline limit accepts 1–10,000 items. The overview reads compact trigger headers to find the next five. A jobs page batches trigger, live and recent-result queries where the store supports them. The timeline draws observed executions and projects eligible future fire times using the connected calendars. Forecasts exclude paused schedules. A projected time does not guarantee execution.

## Logs, audit and diagnostics

The `Logs` section controls a bounded, process-local operational journal. Defaults are shown in the configuration above. Retention and capacity apply together. `MinimumLevel` accepts ASP.NET Core log levels. Disable any category independently, hide target names or mirror new local journal entries to `ILogger`. Disabling `Logs.Enabled` disables the feed and export. The remote feed merges up to 500 recent completions from the available history with connection and command events. Raw SSE payloads, job parameters, credentials and exception bodies are excluded from journal entries. The browser export contains all entries matching the visible filters in the loaded feed.

The command audit is separate. It records actor, scheduler, action, target, result and error type in structured host logs and a bounded in-process queue. `AuditCapacity` defaults to 500 entries. Both capacities accept 1–100,000. Configure `o.Management.AuditSink` for durable storage. A failed sink is logged separately. It cannot change an operation which Quartz has already applied. External writes are outside this audit.

The dashboard withholds exception text, execution logs and progress messages until the host supplies `o.Management.RedactDiagnostic`. Numeric progress stays visible. Return `null` for private text. A host that guarantees a public message convention can opt in to that convention.

```csharp
o.Management.RedactDiagnostic = text =>
    text.StartsWith("PUBLIC:", StringComparison.Ordinal) ? text[7..] : null;
```

## Allow typed jobs

Existing jobs are visible without a catalog. To allow new instances and run parameters, register just the approved implementations and fields.

```csharp
using QuartzSupervisor.Dashboard;
using QuartzSupervisor.Integration;

builder.Services.AddQuartzSupervisor(builder.Configuration.GetSection("Dashboard"), o =>
{
    o.Management.JobTypes.Add(new DashboardJobType(
        "report", "Generate report", typeof(ReportJob).AssemblyQualifiedName!,
        [new DashboardParameter("Days", "Days to include", "int", Required: true)]));
});
```

Use `string`, `int`, `long`, `decimal` or `bool` fields. `Sensitive: true` hides stored values. Values are type-checked on the server. Validate domain-specific limits in the job. A manual override applies to that firing. Remote creation needs compatible approved implementations on both ends. Jobs are created without running them. Non-durable jobs follow Quartz’s last-trigger deletion rules.

The editor supports Once, Simple and Cron schedules plus Holiday and Weekly calendars. Other implementations remain inspectable. Preview the next ten occurrences or the calendar’s effect before saving. Revision checks and write serialization apply within the dashboard process. Concurrent external writes still require operational coordination.

## Timeline limits

The default timeline displays up to 1,000 executions and projected firings. Set `MaxTimelineItems` between 1 and 10,000. Quartz 4 filters history by start time. To include long runs that cross the selected start, the timeline scans at most twice the display limit, with a minimum of 200 starts, up to the selected end. A notice identifies incomplete coverage. Moving the end back lets you inspect older work. Job and trigger history use separate pages.

## Troubleshooting

| Symptom | Check |
| --- | --- |
| 401 or 403 | Host browser scheme, cookie scope, access policies, scheduler resource and session expiry |
| Missing CSS or buttons that do nothing | Static assets, antiforgery, middleware order, `PathBase` and the SignalR handshake |
| Unavailable remote API | Exact route prefix, credentials, permissions on `GET schedulers` and any pinned names |
| Missing history | Native history configuration and schema, retention, node, or time since first connector observation |
| Read-only fields | Role, global/API flags, target capabilities and supported schedule family |

`QuartzSupervisor.Integration` can also serve a trusted programmatic host via `AddQuartzSupervisorIntegration()`. Supply an `ISchedulerDashboardAccess` implementation when using those services from any other user-facing surface.
