# Quartz Supervisor · PostgreSql

PostgreSQL archive for Quartz Supervisor. Share operational history across dashboard hosts.

Install alongside `QuartzSupervisor` and register in your existing ASP.NET Core host before building the app.

```csharp
using QuartzSupervisor.PostgreSql;

builder.Services.AddQuartzSupervisorPostgreSql(builder.Configuration.GetConnectionString("Supervisor")!);
```

[Configuration and retention](https://github.com/nathan5580/QuartzSupervisor/blob/main/docs/monitoring.md) · [Examples](https://github.com/nathan5580/QuartzSupervisor/tree/main/Samples)
