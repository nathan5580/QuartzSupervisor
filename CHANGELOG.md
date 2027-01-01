# Changelog

## 1.0.0-rc.2 · pilot candidate

- Show partial or stale incident coverage. Avoid resolving incidents from truncated history. Open the scoped job, trigger or time window and return focus to the incident.
- Track dropped archive events, overflowing notification queues and failed deliveries separately.
- Prepare a new run from a failed execution. Match only a unique manual trigger on the selected scheduler and job. Leave unconfirmed results open for inspection.
- Check command context and authorization again after waiting. Preserve individual batch outcomes when access changes.
- Keep the chart period distinct from the 24-hour filter. Preserve UTC bounds in schedule review, explain clock changes and improve navigation on narrow screens.
- Exercise the [operator walkthrough](Samples/Browser/README.md#five-minute-operator-exercise) and follow the [pilot and rollback guide](docs/upgrade.md#rc2-pilot) before a wider rollout.

## 1.0.0-rc.1 · release candidate

- Protect operations with the administration policy when it is the only configured write policy. A separate operator policy or role preset still grants narrower access.
- Share archive initialization across concurrent readers and the background writer. An early request can safely open a new store before the first event arrives.
- Keep consecutive confirmation dialogs independent even when an operator reopens a prompt immediately after cancelling it.
- Keep the next job, chart and recent runs together on tablets and short phones. Give selection controls consistent touch targets in WebKit.
- Keep schedule settings, next runs and real execution history together. Job and trigger details share a responsive layout.
- Look up a job inside a new trigger draft. Review proposed changes and projected dates side by side, with calendar exclusions, daylight saving warnings and simultaneous starts.
- Distinguish scheduler health from running jobs across the four interface languages. Use the same language in the local samples.
- Try two simulated APIs with the [browser demo](Samples/Browser/README.md). Static assets and fonts travel with it. Both Chromium and WebKit exercise it offline.
- This candidate is distributed through the tested GitHub artifacts. Review the [upgrade notes](docs/upgrade.md) before switching a production host.

## 0.9.0 · visibility and scale

- Place the next run, trend, active jobs and recent failures in the first viewport on common laptops. Expand the schedule on phones and filter the directory by **Needs attention**.
- Show API aliases in service links and distinguish missing history from zero observed failures.
- Share large local trigger inventories across authorized readers for up to one second with event invalidation. The [performance guide](docs/performance.md) covers opt-out, measured costs and reproducible load checks.
- Test the public library surfaces against 0.2 and 0.8. Exercise real SignalR circuits, commands, disconnection and disposal in CI.

## 0.8.0 · local tool and Docker

- Install `QuartzSupervisor.Tool` to run `quartz-supervisor --demo` or connect one or more APIs from the shell.
- Run the same viewer in a read-only container. API tokens can be supplied by file or environment variable. The browser only connects to the viewer.
- Verify installed assets, live circuits, API isolation and the non-root image in CI. See [viewer documentation](docs/viewer.md).

## 0.7.0 · scheduling and presentation

- Build common cron schedules visually, retain advanced expressions, compare simultaneous starts on the same job and inspect local and UTC times before saving.
- Customize host branding, dark and light defaults, density, grid, links and language. Display settings offer English, French, German and Luxembourgish, plus a full-screen mode where the browser supports it.
- See [display settings](docs/display.md) and [host sign-in](docs/authentication.md).

## 0.6.0 · incidents and storage

- Monitor failures, slow or missing jobs, service health, local misfires and node capacity without keeping a browser open. Configure quiet hours, recovery and delivery to a webhook, Slack, Teams, Discord or SMTP.
- Retain selected operational events using SQLite, PostgreSQL, SQL Server or an existing host store. Read them from **Archive** and include them in **Insights**.
- Send low-cardinality metrics and traces to the host's OpenTelemetry pipeline. No destination is configured by default.
- All monitoring extensions are opt-in. See the [operating guide](docs/monitoring.md) for visibility, retention and sampling limits.

## 0.4.0 · combined 0.3 and 0.4 candidate

- Register an existing ASP.NET Core host with `AddQuartzSupervisor()` and `UseQuartzSupervisor()`. Previous names remain available.
- **Migration from 0.2** — the dashboard now starts read-only. Explicitly enable operations with `AllowOperations()` or set `ReadOnly = false`. Also set `AdministrationEnabled = true` for administrative controls, or use `AllowAdministration()` to enable both. Configure your host policies first.
- Add a role preset, independent audit access, per-API environments and browser favorites. Shortcuts are saved on this browser under the current identity and mount, subject to current scheduler visibility.
- View several services at once. Inspect selected jobs, triggers, late schedules, failures and live runs. The late count considers eligible triggers over one minute past their next fire time on a running scheduler.
- Compare scheduler capacity, latencies, outcomes, the busiest hours and projected starts under **Insights**. Reports use bounded samples from retained history. Coverage indicators identify partial or missing data.
- Ship portable debugging symbols and a protected Trusted Publishing workflow with an offline release rehearsal.

## 0.2.0

- Introduced the Quartz 3 connector, multi-API discovery, portable samples, live activity charts and configurable event logs.
