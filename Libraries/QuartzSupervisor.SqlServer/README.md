# Quartz Supervisor · SqlServer

SQL Server archive for Quartz Supervisor. Retain execution summaries, incidents and audit entries.

Install alongside `QuartzSupervisor` and register in your existing ASP.NET Core host before building the app.

```csharp
using QuartzSupervisor.SqlServer;

builder.Services.AddQuartzSupervisorSqlServer(builder.Configuration.GetConnectionString("Supervisor")!);
```

[Configuration and retention](https://github.com/nathan5580/QuartzSupervisor/blob/main/docs/monitoring.md) · [Examples](https://github.com/nathan5580/QuartzSupervisor/tree/main/Samples)
