# Changelog

## 0.4.0 · combined 0.3 and 0.4 candidate

- Register an existing ASP.NET Core host with `AddQuartzSupervisor()` and `UseQuartzSupervisor()`. Previous names remain available.
- **Migration from 0.2** — the dashboard now starts read-only. Explicitly enable operations with `AllowOperations()` or set `ReadOnly = false`. Also set `AdministrationEnabled = true` for administrative controls, or use `AllowAdministration()` to enable both. Configure your host policies first.
- Add a role preset, independent audit access, per-API environments and browser favorites. Shortcuts are saved on this browser under the current identity and mount, subject to current scheduler visibility.
- View several services at once. Inspect selected jobs, triggers, late schedules, failures and live runs. The late count considers eligible triggers over one minute past their next fire time on a running scheduler.
- Compare scheduler capacity, latencies, outcomes, the busiest hours and projected starts under **Insights**. Reports use bounded samples from retained history. Coverage indicators identify partial or missing data.
- Ship portable debugging symbols and a protected Trusted Publishing workflow with an offline release rehearsal.

## 0.2.0

- Introduced the Quartz 3 connector, multi-API discovery, portable samples, live activity charts and configurable event logs.
