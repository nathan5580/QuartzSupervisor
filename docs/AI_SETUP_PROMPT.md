# Guided integration prompt

Paste the following into a coding assistant at the root of the application that should host Quartz Supervisor.

---

Integrate Quartz Supervisor with the smallest complete change that fits this host. Follow the [quick start](../README.md) and [host configuration](configuration.md).

1. Inspect the target frameworks, existing scheduler and hosted-service registrations, storage, route prefixes, browser sign-in, authorization policies, deployment model and secrets provider. Preserve existing jobs, schemas and application endpoints.
2. Choose a matching topology. For Quartz 4 use an embedded dashboard in an ASP.NET Core 10 or 11 app or a central host with one `AddApi` per service. Use unique aliases even when native scheduler names coincide. On a Quartz 3 host use only `QuartzSupervisor.Quartz3` and its authenticated `MapQuartzSupervisorApi`. Keep different Quartz major versions in separate processes.
3. Check package availability. Use the local feed or a project reference when needed. State the mount path, topology and access model. Ask only for essential information absent from the repository. Never request secret values.
4. Register `AddQuartzSupervisor` and call `UseQuartzSupervisor` after host authentication and authorization. If antiforgery and static assets are already registered, use `MapQuartzSupervisor` directly. Preserve `UsePathBase` before routing and verify the host’s existing routes.
5. Keep authentication enabled for shared hosts. Start read-only and use the host's policies for access, viewing, operations, administration, logs and audit. Only use `AllowOperations()` or `AllowAdministration()` where the permission model explicitly calls for it. Apply resource-aware checks to qualified scheduler names. Use authenticated server-side clients for HTTP and event streams. Keep logout and role revalidation in the host.
6. Only expose approved typed parameters. Keep stored secrets hidden and diagnostics withheld unless a safe redactor is provided. Configure journal categories, retention and severity. Add a durable audit sink, archive store, OpenTelemetry or notification channels only when requested. Clarify who can access retained events and configure retention and redaction accordingly. Keep native history and database ownership with each scheduler host.
7. Verify the actual mounted page, static assets and live SignalR connection from a non-production browser. Exercise a harmless job, cancellation, history, a trigger preview, filters and chart/list switching. Test the read-only server boundary, denied roles, custom paths, duplicate names, offline APIs and polling fallback. Confirm the UI remains usable on mobile, in both themes and with reduced motion.

Report the changed files, non-secret configuration keys, permission boundaries and actual verification results. State which capabilities are unavailable on each target. Cancellation is cooperative. Forecast times are projections. Run mutations only on isolated test schedulers. Keep publishing and deployment separate from integration unless explicitly requested.
