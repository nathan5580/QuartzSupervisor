# Quartz Supervisor · quick start

[Français](Demarrage.md) · [Integration guide](https://github.com/nathan5580/QuartzSupervisor#embed-beside-your-scheduler)

Extract the complete demo archive. You need the [ASP.NET Core 11 runtime](https://dotnet.microsoft.com/download/dotnet/11.0) or the .NET 11 SDK. No database or credentials are required.

| Example | macOS | Bash |
| --- | --- | --- |
| One local scheduler | Open `Demo.command` | `bash launch.sh demo` |
| Two APIs | Open `Multi-API.command` | `bash launch.sh multi` |

The terminal prints the loopback address. On Mac, the browser opens automatically. Ctrl+C stops the services. The examples keep data in memory and allow local commands. Avoid exposing them on a network.

In the first example, run `daily-summary` from **Jobs**. Watch its progress, switch between volume and p95 in **Overview**, then select a bar to inspect the runs. The validation job fails on purpose so you can explore the failure in **Logs**.

The second example generates two short-lived credentials with OpenSSL. The schedulers share a name. Try putting `stock` (Quartz 3) on standby, then switch to `orders` (Quartz 4, read-only). The other service keeps running.

## Windows

From the extracted folder, run the embedded demo with PowerShell.

```powershell
cd Embedded
dotnet Embedded.dll --environment Development --urls http://127.0.0.1:5284
```

Open [Quartz Supervisor](http://127.0.0.1:5284/quartz-supervisor/). Stop the process with Ctrl+C.

## Connect your own APIs

From the extracted folder, run the local viewer in a terminal.

```sh
cd Standalone
dotnet QuartzSupervisor.Standalone.dll --Api https://orders.example/quartz-api
```

Use the `Token` environment variable for a single bearer credential. To connect two services, set `Apis__orders__Url`, `Apis__orders__Token`, `Apis__stock__Url` and `Apis__stock__Token`, then run the same application without `--Api`. Use HTTPS for remote credentials. Run with `--help` for options.

The [local viewer](http://127.0.0.1:5210/) starts read-only. For a shared dashboard, use the [authenticated ASP.NET Core extension](https://github.com/nathan5580/QuartzSupervisor/blob/main/docs/configuration.md).
