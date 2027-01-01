# Run Quartz Supervisor without changing your web application

Choose the standalone tool for a local operator or a private Docker test. Both use the same ASP.NET Core dashboard and the same server-side HTTP clients as an embedded host. For shared access use the [authenticated web extension](authentication.md).

## One command to explore

For RC2 use the [isolated pilot instructions](upgrade.md#rc2-pilot). The command below uses the published RC1.

Install [QuartzSupervisor.Tool](https://www.nuget.org/packages/QuartzSupervisor.Tool/1.0.0-rc.1) from NuGet.org with the .NET 11 SDK.

```sh
dotnet tool install --global QuartzSupervisor.Tool --version 1.0.0-rc.1
quartz-supervisor --demo
```

Open [the viewer](http://127.0.0.1:5210/) and try **Jobs** or **Insights**. The four demo jobs run in memory. You can manually trigger a job, pause scheduling or watch the progress of a long run. No external API or database is used. Stop with Ctrl C. For an isolated installation, use `--tool-path ./tools` in place of `--global` and launch `./tools/quartz-supervisor`.

## Connect your own APIs

```sh
quartz-supervisor --api https://orders.example/quartz-api
quartz-supervisor --api orders=https://orders.example/quartz-api --api stock=https://stock.example/quartz-api --language fr
```

Use a Quartz 4 HTTP API or the [Quartz 3 connector](../Libraries/QuartzSupervisor.Quartz3/README.md). The URL points to the API root. The viewer discovers schedulers and qualifies names with each API alias. Use one stable alias per service.

| Option | Default | Purpose |
| --- | --- | --- |
| `--api [name=]URL` | None | Repeat for additional services |
| `--config FILE` | None | Read one explicit JSON file, then apply environment and command-line overrides |
| `--demo` | Off | Run a local, disposable scheduler in isolation |
| `--port NUMBER` | 5210 | Use 0 for an available loopback port |
| `--path /schedules` | `/quartz-supervisor` | Mount the dashboard here |
| `--title NAME` | Quartz Supervisor | Override the header and document title |
| `--language CODE` | en | Use en, fr, de, lb or auto |
| `--allow-control` | Off for remote APIs | Allow operational commands on this workstation. The container rejects it. Administrative editing is disabled in both viewers |
| `--version`, `--help` | | Print the installed version or options |

For the default unnamed API set `QS_TOKEN` or `QS_TOKENFILE`. For an alias such as `orders`, set `QS_APIS__orders__TOKEN` or `QS_APIS__orders__TOKENFILE`. Prefer a private file or a secret provider. A token file contains the bearer value only. HTTPS is required for tokens except on loopback. URLs cannot contain credentials, query strings or fragments. The program does not accept a token argument.

```json
{
  "Title": "Operations",
  "Port": 5210,
  "Branding": { "Language": "auto", "Theme": "system" },
  "Apis": {
    "orders": { "Url": "https://orders.example/quartz-api", "Environment": "Production", "ReadOnly": true },
    "stock": { "Url": "https://stock.example/quartz-api", "Schedulers": ["Warehouse"], "Environment": "Test" }
  },
  "Logs": { "MinimumLevel": "Warning" },
  "Alerts": { "Enabled": true, "ConsecutiveFailures": 3 }
}
```

Save the JSON in `viewer.json` and run `quartz-supervisor --config ./viewer.json`. The installed tool ignores unrelated appsettings files in your working directory. Configuration keys use the `QS_` environment prefix and two underscores between sections. The portable `Samples/Standalone` build also accepts its older unprefixed environment keys. Do not mix the demo with API settings.

## Docker

Build from the repository root. The runtime image runs as a non-root user and only permits read access. Publish to loopback and use an isolated container network.

```sh
docker build -t quartz-supervisor:local .
docker run --rm --read-only --tmpfs /tmp:rw,nosuid,size=64m \
  -p 127.0.0.1:5210:8080 quartz-supervisor:local --demo
```

To view a remote service, replace `--demo` with `--api orders=https://orders.example/quartz-api`. To mount a credential, put these options before the image name and grant the container user permission to read the mounted file.

```sh
--mount type=bind,src="$PWD/orders.token",dst=/run/secrets/orders,readonly \
-e QS_APIS__orders__TOKENFILE=/run/secrets/orders
```

The HTTP listener is reachable inside the container network. Keep it private, publish only on `127.0.0.1` and use a current [Docker Engine](https://docs.docker.com/engine/network/port-publishing/). Do not use host networking. The origin and host checks complement the network boundary. This viewer has no sign-in page. Use the ASP.NET Core extension for a gateway, custom domain, user accounts or an audit trail by operator. The Dockerfile builds locally and the CI job exercises it without pushing an image to a registry.
