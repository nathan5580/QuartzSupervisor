# Monitor Quartz without an open browser

Use only the features that fit your deployment. The dashboard starts with live updates and a bounded journal. Incident detection, outgoing notifications, telemetry sampling and durable storage are opt-in. A single background reader in the dashboard process shares observations across all browsers. It has read access to configured schedulers and uses host-owned connections. It never uses an operator's browser session.

## Start with local incidents

```csharp
using QuartzSupervisor.Dashboard;

builder.Services.AddQuartzSupervisor(o => o.Alerts(a => a
    .OnConsecutiveFailures(3)
    .OnDurationExceeded(TimeSpan.FromMinutes(10))
    .OnSchedulerOffline()
    .NotifyOnRecovery()));
```

Open the incident summary on the overview or on an individual scheduler. The list shows open incidents first, followed by recent recoveries. Alerts go to the host logger even when no destination is configured. Run the embedded development sample and wait for its deliberate validation failure. To try the full incident cycle, enable the standby rule, select Standby, wait for the incident and select Start.

## Send a notification

Place the destination in a host secret provider. These addresses often contain credentials. Choose a format accepted by the receiving endpoint. Register multiple destinations by calling the methods again.

```csharp
using QuartzSupervisor.Integration;

builder.Services.AddQuartzSupervisor(o => o.Alerts(a =>
{
    a.IncludeTargetNames = false;
    a.Standby = true;
    a.Misfires = true;
    a.Saturation = TimeSpan.FromMinutes(2);
    a.ErrorRatePercent = 25;
    a.MinimumRuns = 20;
    a.DurationMultiplier = 3;
    a.WatchJob("orders/Billing", "reports", "daily", TimeSpan.FromHours(26));
    a.Webhook(builder.Configuration["Alerts:Url"]!, WebhookFormat.Slack);
}));
```

| Destination | Registration on the alert options |
| --- | --- |
| HTTPS JSON | `a.Webhook(url)` with a `SupervisorAlert` payload |
| Slack | `a.Webhook(url, WebhookFormat.Slack)` |
| Teams workflow accepting Adaptive Cards | `a.Webhook(url, WebhookFormat.Teams)` |
| Discord | `a.Webhook(url, WebhookFormat.Discord)` |
| SMTP with STARTTLS | `a.Email(host, sender, recipient, credentials, port: 587)` |
| Existing notification pipeline | `a.SendTo(destination)` or register a singleton `IAlertDestination` |

Webhooks reject redirects and addresses with embedded user information. HTTP is for local loopback fixtures only. Destinations get the scheduler name and an incident summary. Target names are optional. The sender excludes job data and diagnostic bodies. Protect destination settings and treat scheduler and target names as operational metadata.

Each rule opens once per affected resource. The reader retries a suppressed opening while its condition persists. Quiet hours use UTC and can cross midnight. A recovery is sent only for an opening previously queued, outside quiet hours and with recovery enabled. The cooldown applies to a new opening of the same rule and target. Delivery is best effort with a 10-second limit per destination. A full queue or a destination failure is logged. For durable delivery, plug in a host queue. Keep one alerting instance per target set to avoid repeated notifications from independent dashboard replicas.

## Tune the reader

Pass `builder.Configuration.GetSection("Dashboard")` to `AddQuartzSupervisor`. A callback can still supply secret-backed destinations. This example enables alerts and prepares archive options. Register a storage adapter separately.

```json
{
  "Dashboard": {
    "Alerts": {
      "Enabled": true,
      "Interval": "00:00:15",
      "Window": "00:15:00",
      "ConsecutiveFailures": 3,
      "MaxDuration": "00:10:00",
      "Cooldown": "00:05:00",
      "QuietStartUtc": "22:00:00",
      "QuietEndUtc": "06:00:00",
      "Recovery": true
    },
    "Archive": {
      "Retention": "30.00:00:00",
      "IncludeActors": false,
      "IncludeTargets": true,
      "Logs": false,
      "QueueCapacity": 4096
    }
  }
}
```

The reader runs every 15 seconds by default. It checks up to four schedulers concurrently and reads up to 500 recent completions per scheduler. Use a shorter interval for high throughput. Observations can miss short states, bursts larger than a page and events outside Quartz retention. Displayed counts reflect what the service and its history expose. Enable history in remote services to evaluate completion rules. Missing history does not count as a recovery.

- A failure streak ignores cancelled and skipped entries. A successful completion ends the incident. Set the threshold to zero to disable the rule.
- The error rate uses the configured window and minimum completed runs. The duration multiplier compares the latest run with the median of five to twenty preceding successes in that window.
- Maximum duration and sustained capacity compare current work with the connected node's capacity. Running jobs can be node-local in clusters. The missing-job clock starts when observation begins.
- Trigger misfires use the local Quartz listener. Remote services vary in event coverage. A misfire clears after one observation window without another occurrence.
- In-memory state retains up to 2,000 open and 500 resolved incidents. Restarting the process resets live rule state. Archived incident events remain available for the configured retention.

## Keep selected records

Install one provider package next to `QuartzSupervisor`. Configure a dedicated database or schema for each trust boundary. Protect the file or server with the same access controls as the scheduler.

```csharp
using QuartzSupervisor.Sqlite;

builder.Services.AddQuartzSupervisorSqlite("Data Source=supervisor.db");
builder.Services.AddQuartzSupervisor(o =>
{
    o.Management.Archive.Retention = TimeSpan.FromDays(14);
    o.Management.Archive.Logs = true;
});
```

| Package and namespace | Registration |
| --- | --- |
| `QuartzSupervisor.Sqlite` | `builder.Services.AddQuartzSupervisorSqlite(connectionString)` |
| `QuartzSupervisor.PostgreSql` | `builder.Services.AddQuartzSupervisorPostgreSql(connectionString)` |
| `QuartzSupervisor.SqlServer` | `builder.Services.AddQuartzSupervisorSqlServer(connectionString)` |
| `QuartzSupervisor.Persistence` | `builder.Services.AddQuartzSupervisorArchive(connectionFactory, dialect)` |

The adapter creates one table, `qs_supervisor_events`, with lookup and expiry indexes. It does not modify Quartz's job store. For restricted database users, apply the SQL returned by `SqlArchive.Schema(dialect)` separately and pass `createSchema: false`. Use stable, unique API and scheduler names. Reads are scoped to the exact scheduler and record category. All writers sharing a table must use the same retention and trust boundary. The hourly prune covers the entire table.

**Archive** filters by category, time and text. **Insights** merges retained executions with recent history and counts each execution ID once per scheduler. It reads a bounded sample of up to 10,000 retained records divided across connected schedulers. The chart indicates incomplete or unavailable sources. Oversized bursts, replicated writers or an unavailable archive can affect coverage.

`Executions`, `Alerts`, `Audit` and `Connections` default to true. Enable `Logs` for journal metadata. Retention defaults to 30 days. Actors are off by default. Set `IncludeTargets = false` to omit target names and execution detail from storage and reads. Changing options does not erase older rows before expiry. Diagnostics, parameters, progress messages, credential values and execution log bodies are excluded. The dashboard checks view, log and audit permissions on reads. Custom stores implement `ISupervisorStore` and must isolate scheduler names, deduplicate repeated IDs and honor cancellation.

Writes use a bounded queue and transactions of up to 100 events. An unavailable store retries every five seconds. The host logs dropped events on overflow. Use a dedicated audit sink for compliance requirements that need delivery guarantees.

## Interpreting incomplete observations

The incident list reports unreadable sources and marks a sample as stale after two monitoring intervals plus ten seconds. Truncated history can leave part of a rule's time window unobserved. In that case the monitor cannot establish a missing run or a recovery from missing evidence alone. A hidden target opens the surrounding time window without a resource name.

Preparing a new run reads the current job. Confirmation schedules new work with its own effects. A unique manual trigger can link a native request to its execution. When a connector cannot identify it, inspect the filtered history. Never use proximity in time as proof of a match.

A lost response can leave the outcome unknown. The audit entry has `Succeeded = false` and `Error = "Unconfirmed"` in this case. Check the scheduler before repeating a command. Bulk results distinguish rejected, unsent and uncertain items. Successful and uncertain items leave the selection.

## Export metrics and traces

Install `QuartzSupervisor.OpenTelemetry` and call `builder.Services.AddQuartzSupervisorTelemetry()` from the matching namespace. The adapter attaches to the host's OpenTelemetry configuration. Select exporters in the host. The dashboard configures no collector address.

| Meter or activity source | Instruments |
| --- | --- |
| `QuartzSupervisor` metrics | `quartz.supervisor.commands`, `quartz.supervisor.executions`, `quartz.supervisor.duration` in seconds, `quartz.supervisor.incidents` |
| Archive queue | `quartz.supervisor.archive.dropped` counts events lost on overflow |
| Alert queue | `quartz.supervisor.notifications.overflow` counts overflows |
| Alert delivery | `quartz.supervisor.notifications.failed` counts failed sends by channel |
| `QuartzSupervisor` traces | `quartz.command` and `quartz.execution` |

Labels use operation types and outcomes. Execution spans describe observed completions after startup. For complete application traces, instrument the job host too. Check existing policies for sampling, resource names and export destinations.
