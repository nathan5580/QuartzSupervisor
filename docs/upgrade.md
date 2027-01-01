# Move to 1.0.0-rc.2

## RC2 pilot

Use the verified RC2 feed. To build it locally from the complete checkout, run the following in a fresh working tree with the .NET 11 SDK.

```sh
dotnet build QuartzSupervisor.slnx -c Release
for project in Libraries/*/*.csproj; do
  dotnet pack "$project" -c Release --no-build -o artifacts/packages || exit 1
done
GITHUB_SHA=$(git rev-parse HEAD) python3 scripts/verify-packages.py
feed="$PWD/artifacts/release"
```

With a prebuilt kit, set `feed` to the absolute path of its extracted `NuGet` folder instead. Verify the manifest with `(cd "$feed" && shasum -a 256 -c SHA256SUMS)`. Install the viewer in a new directory and run the in-memory example on loopback.

```sh
dotnet tool install QuartzSupervisor.Tool --version 1.0.0-rc.2 --source "$feed" --tool-path ./pilot-tools
./pilot-tools/quartz-supervisor --demo
```

For an embedded pilot, add the following to a test copy of the web project inside its existing `Project` element. Keep the usual sources for third-party dependencies. Update any existing direct references rather than adding duplicates.

```xml
<PropertyGroup>
  <RestoreAdditionalProjectSources>$(RestoreAdditionalProjectSources);$(PilotFeed)</RestoreAdditionalProjectSources>
</PropertyGroup>
<ItemGroup>
  <PackageReference Include="QuartzSupervisor" Version="1.0.0-rc.2" />
</ItemGroup>
```

Run `dotnet restore -p:PilotFeed="$feed"` then `dotnet build --no-restore`. Use the host's normal authentication, mount path and per-service credentials. Keep a copy of the previous binaries, configuration and package lock file.

1. For the first two business days, observe in read-only mode. Check each API alias, permissions, history coverage, notification delivery and archive health. Exercise a disconnect and a stale source. Confirm that protected data stays hidden.
2. On days three to five, grant operations only for an isolated test workload. Have five operators diagnose an incident. Record elapsed time, target, action and observed result. Require four of five to reach the right diagnosis within one minute and zero unintended commands.
3. Stop on unauthorized access, duplicate commands, misleading recovery, loss of protected data or silent observation gaps. Disable writes, preserve the audit trail and restore the previous host and configuration. Verify login, live updates and a read-only query on each API. Reconcile any uncertain operation against the scheduler before retrying. Reverting the viewer cannot undo scheduler changes.
4. Record the go/no-go decision. A stable release requires a separate version, fresh package checks and explicit publication. After publication test a clean installation, then check the service and its monitoring again at 24 and 72 hours.

## Published version

[RC1 remains available from NuGet.org](https://www.nuget.org/packages/QuartzSupervisor/1.0.0-rc.1). Keep all direct `QuartzSupervisor*` references on the same candidate version. For a first installation, follow [Start here](../README.md#start-here).

## Choose where it runs

| Host | Install in that process | Verify before rollout |
| --- | --- | --- |
| ASP.NET Core 10 or 11 with Quartz 4 | `QuartzSupervisor` | Keep your scheduler and store configuration. Align direct Quartz 4 references with 4.10.1. |
| Central dashboard | `QuartzSupervisor` | Register one API per alias. Keep credentials and outbound HTTP clients server-side. |
| Service running Quartz 4 | Native Quartz HTTP API | Verify the route, authentication and service capabilities. Add execution history on the scheduler if you need it. |
| Service running Quartz 3.18.1 or later in the 3.x line on .NET 8 or later | `QuartzSupervisor.Quartz3` | Keep the 3.x scheduler in its own process. Test access to its authenticated connector before enabling commands. |
| Local viewer | `QuartzSupervisor.Tool` on .NET 11 | Start with `quartz-supervisor --demo`. Use `--api` for actual services in a separate invocation. |

CI installs the dashboard into clean .NET 10 and 11 applications. It runs the multi-API example against 3.22.15 and 4.10.1 and repeats it against 3.18.1 and 4.3.0. The latter is a remote service test. See the [capability table](configuration.md) before connecting older services. Quartz 2, arbitrary REST APIs and direct access to scheduler tables are outside the connector contracts.

## Existing installations

The longer `AddQuartzSupervisorDashboard` and `UseQuartzSupervisorDashboard` entry points still work. Register a single dashboard and keep the original mount path. The current CI compares the exported .NET package APIs against the 0.2.0, 0.8.0 and 1.0.0-rc.1 source baselines. This checks API compatibility. Operational defaults still need review.

| Check | Action |
| --- | --- |
| A 0.2 installation could change jobs | The new default is read-only. Keep that default until you have checked sign-in, or grant operations explicitly with `AllowOperations("QuartzOps")` using an existing policy. |
| A user needs to create schedules or delete jobs | Grant administration explicitly with `AllowAdministration("QuartzAdmin")` and verify the host and the target allow the command. When this is your only write policy, it also protects operations. Register the allowed job types before permitting creation. |
| Roles already use `viewer`, `operator`, `administrator`, `auditor` | Use `UseRoles()` to apply the [preset](configuration.md#two-lines-for-an-authenticated-host). Enable administration separately if necessary. |
| Host already maps assets and installs antiforgery | Call `MapQuartzSupervisor()` after the existing middleware. Otherwise use `UseQuartzSupervisor()`. |
| Existing multi-service setup | Keep API aliases stable. Verify credentials and per-API read-only flags independently. Separate schedulers may have identical native names. |
| Need history beyond a restart | Enable a [separate archive](monitoring.md) and check retention before the cutover. It collects observed events from activation onward. |

## Verify in staging

1. Open the dashboard anonymously, then as a viewer and as an operator. Confirm that the viewer cannot change jobs, view restricted logs or reach an unassigned scheduler.
2. Trigger a harmless job in a test scheduler. Follow the run in a second browser, inspect the result and confirm the audit entry. Try standby and resume only on an isolated test service.
3. Preview a schedule through a local clock change, then go back to editing. Confirm that the service state is unchanged.
4. Restart the dashboard. Confirm that the schedulers and their own data are unaffected. Verify optional archive entries independently from native history and check any configured test notifications.

Keep the previous package feed, host configuration and deployment together for rollback. Revert the host deployment as a unit if needed. Dashboard installation does not migrate Quartz stores. Treat changes to Quartz itself or to the host's schema as a separate deployment with its own backup and rollback plan.
