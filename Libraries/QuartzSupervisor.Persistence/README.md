# Quartz Supervisor · Persistence

Provider-independent, bounded SQL archive for Quartz Supervisor. Store execution summaries, audit entries, incidents and service availability.

Install alongside `QuartzSupervisor` and register in your existing ASP.NET Core host before building the app.

Install the SQLite, PostgreSQL or SQL Server adapter for your provider. This package also accepts a host-owned DbConnection factory.

[Configuration and retention](https://github.com/nathan5580/QuartzSupervisor/blob/main/docs/monitoring.md) · [Examples](https://github.com/nathan5580/QuartzSupervisor/tree/main/Samples)
