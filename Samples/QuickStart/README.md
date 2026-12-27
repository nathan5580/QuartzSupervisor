# Quartz Supervisor · quick start

[Français](Demarrage.md) · [Integration guide](https://github.com/nathan5580/QuartzSupervisor#embed-beside-your-scheduler)

Extract the complete demo archive. You need the [ASP.NET Core 11 runtime](https://dotnet.microsoft.com/download/dotnet/11.0) or the .NET 11 SDK. No database or credentials are required.

| Example | macOS | Windows | Any terminal |
| --- | --- | --- | --- |
| One local scheduler | `Demo.command` | `Demo.cmd` | `dotnet QuartzSupervisor.Demo.dll demo` |
| Two APIs | `Multi-API.command` | `Multi-API.cmd` | `dotnet QuartzSupervisor.Demo.dll multi` |

Open the printed loopback address. The launcher also opens your browser on macOS and Windows unless `QS_OPEN=0`. Use **Ctrl+C** to stop the services. Jobs and execution data live in memory. Keep the examples local because the demo controls are anonymous.

The browser selects a supported language. To start in English, append `en` to either terminal command. You can also use `fr`, `de` or `lb`. On macOS and Linux, `bash launch.sh demo en` and `bash launch.sh multi en` work as well. Add `--check` to test startup and stop immediately.

In the first example, run `daily-summary` from **Jobs**. Watch its progress, switch between volume and p95 in **Overview**, then select a bar to inspect the runs in that interval. The `validation-example` job fails on purpose.

The second example generates two short-lived credentials in memory. The schedulers share a name. Try putting `stock` (Quartz 3) on standby, then switch to `orders` (Quartz 4). The read-only service keeps running.

## Connect your own APIs

From the extracted folder, run the local viewer in a terminal.

```sh
cd Standalone
dotnet QuartzSupervisor.Standalone.dll --api https://orders.example/quartz-api
```

Use the `Token` environment variable for a single bearer credential. To connect two services, set `Apis__orders__Url`, `Apis__orders__Token`, `Apis__stock__Url` and `Apis__stock__Token`, then run the same application without `--Api`. Use HTTPS for remote credentials. Run with `--help` for options.

The [local viewer](http://127.0.0.1:5210/) starts read-only. For a shared dashboard, use the [authenticated ASP.NET Core extension](https://github.com/nathan5580/QuartzSupervisor/blob/main/docs/configuration.md).
