# Contributing

## Local workflow

Use the SDK selected by `global.json`. The browser package test also needs the ASP.NET Core 10 runtime. The test suite uses real schedulers, local authenticated HTTP servers and a disposable SQLite database.

```sh
dotnet restore QuartzSupervisor.slnx
dotnet format QuartzSupervisor.slnx --verify-no-changes --no-restore
dotnet build QuartzSupervisor.slnx -c Release --no-restore
dotnet test QuartzSupervisor.slnx -c Release --no-build
dotnet run --project Samples/Embedded --no-launch-profile -- --environment Development --urls http://127.0.0.1:5000
```

Open [the in-memory demo](http://127.0.0.1:5000/quartz-supervisor/). Anonymous control is intended for a local development instance. Production requires authentication. The sample supplies no production sign-in.

To test authenticated browser sessions, set `Dashboard__RequireAuthentication=true` and `Dashboard__DemoAuthentication=true` in Development only. Send `POST /demo/session` with an `X-Dashboard-Demo-Role` header of `reader`, `operator` or `administrator` in an isolated browser context. The response sets a signed 30-minute cookie. The browser tests show how to reuse it for the SignalR handshake.

## Verify the packages

From the repository root, build Release as above and stage the candidate in a fresh `artifacts/release` directory. The API compatibility check uses Git history. Use a full clone when running it locally.

```sh
for project in Libraries/*/*.csproj; do
    dotnet pack "$project" -c Release --no-build --no-restore -o artifacts/packages
done
python3 scripts/verify-packages.py
bash scripts/check-api.sh
```

The browser consumer references the packaged UI from this feed with no project reference or host Razor files. For successive rebuilds of the same version use a fresh `NUGET_PACKAGES` location to avoid stale packages. Run the following in a fresh shell. Use Node.js 24 or newer.

```sh
export NUGET_PACKAGES="$(mktemp -d)"
dotnet publish Tests/Browser/Consumer -c Release -f net11.0 -o artifacts/browser/net11.0
dotnet publish Tests/Browser/Consumer -c Release -f net10.0 -o artifacts/browser/net10.0
cd Tests/Browser
npm ci
npx playwright install chromium webkit
npm test
BROWSER=webkit npm test
```

See the [large inventory and SignalR checks](docs/performance.md) to reproduce the load tests. CI also builds older service hosts with `-p:Quartz3Version=3.18.1 -p:UsePackagedConnector=true` and `-p:QuartzVersion=4.3.0` in separate artifact directories. The current dashboard remains on Quartz 4.10.1 for those checks.

## Run several APIs

Run `bash Samples/package.sh` from the repository root with the .NET 11 SDK, `zip` and `unzip` to produce `artifacts/QuartzSupervisor-Demo.zip`. Extract the archive and run `bash launch.sh multi` with OpenSSL available. The [quick start](Samples/QuickStart/README.md) also covers the single-scheduler example and local viewer.

To run individual services from source, start these samples in separate shells. Set the sample tokens with your local secret provider. Use a distinct test-only token for each service. Both loopback hosts intentionally use `DefaultQuartzScheduler`.

| Project | Environment | Command |
| --- | --- | --- |
| Connector | `DemoToken`, optional `AllowControl=true` | `dotnet run --project Samples/Quartz3Api --no-launch-profile` |
| Native API | `DemoToken` | `dotnet run --project Samples/Quartz4Api --no-launch-profile` |
| Viewer | `Apis__stock__Token` for the connector and `Apis__orders__Token` for the native API | `dotnet run --project Samples/Standalone --no-launch-profile -- --Apis:stock:Url http://127.0.0.1:5203/quartz-api --Apis:orders:Url http://127.0.0.1:5204/quartz-api` |

Open [the directory](http://127.0.0.1:5210/). The viewer starts read-only. Add `--AllowControl true` only for isolated tests. For shared access use the authenticated [extension](README.md).

## Project images

The [SVG mark](Libraries/QuartzSupervisor.Dashboard/wwwroot/quartz-mark.svg) is the source for the [128 px package icon](Libraries/QuartzSupervisor.Dashboard/icon.png) used by all nine NuGet packages. The [social preview](docs/images/social-preview.png) and the [interface captures](docs/images) use only the isolated examples. Keep real scheduler names and production logs out of screenshots.

## Project boundaries

- `QuartzSupervisor.Integration` contains discovery, queries, commands and live events. Use public Quartz APIs. Keep the application’s scheduler, job store and migrations under host control.
- `QuartzSupervisor.Dashboard` contains the ASP.NET Core extension, authorization and Razor UI. Check server-side permissions on every read and write.
- `QuartzSupervisor.Quartz3` is compiled against the older API and shares a small DTO contract as source. Keep its process independent from the 4.x dashboard host.
- Keep nullability, warnings as errors, central package versions and the existing asynchronous naming conventions. Include regression tests and update documentation when behavior changes.

Use test schedulers for every mutation. Verify deployment prefixes, authenticated circuits, read-only and partial-outage behavior. Check keyboard navigation, both themes, reduced motion and small screens. In bug reports, provide versions, topology, sanitized reproduction steps and expected results. Keep credentials, job payloads and production names private. Follow [SECURITY.md](SECURITY.md) for private disclosure.
