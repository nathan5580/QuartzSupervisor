# Quartz Supervisor · OpenTelemetry

OpenTelemetry meters and traces for Quartz Supervisor. Use your existing .NET exporters.

Install alongside `QuartzSupervisor` and register in your existing ASP.NET Core host before building the app.

```csharp
using QuartzSupervisor.OpenTelemetry;

builder.Services.AddQuartzSupervisorTelemetry();
```

[Configuration and retention](https://github.com/nathan5580/QuartzSupervisor/blob/main/docs/monitoring.md) · [Examples](https://github.com/nathan5580/QuartzSupervisor/tree/main/Samples)
