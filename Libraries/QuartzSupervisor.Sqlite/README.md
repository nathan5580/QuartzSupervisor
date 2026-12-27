# Quartz Supervisor · Sqlite

SQLite archive for Quartz Supervisor. Persist selected scheduler records locally across restarts.

Install alongside `QuartzSupervisor` and register in your existing ASP.NET Core host before building the app.

```csharp
using QuartzSupervisor.Sqlite;

builder.Services.AddQuartzSupervisorSqlite(builder.Configuration.GetConnectionString("Supervisor")!);
```

[Configuration and retention](https://github.com/nathan5580/QuartzSupervisor/blob/main/docs/monitoring.md) · [Examples](https://github.com/nathan5580/QuartzSupervisor/tree/main/Samples)
