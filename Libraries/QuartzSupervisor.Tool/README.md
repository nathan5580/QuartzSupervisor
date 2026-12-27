# Quartz Supervisor · Tool

Start a dashboard on your own machine with the .NET 11 SDK and ASP.NET Core runtime. Open the printed local URL. No external API or database is required for the in-memory demo.

```sh
quartz-supervisor --demo
quartz-supervisor --api https://orders.example/quartz-api
quartz-supervisor --api orders=https://orders.example/quartz-api --api stock=https://stock.example/quartz-api
```

Remote services are read-only by default. Keep bearer tokens out of command history. Supply them through `QS_TOKEN`, `QS_APIS__orders__TOKEN` or a corresponding token file. See [viewer and Docker settings](https://github.com/nathan5580/QuartzSupervisor/blob/main/docs/viewer.md).
