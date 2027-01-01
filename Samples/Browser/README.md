# Quartz Supervisor in your browser

[Try the simulation](https://n8.lu/apps/quartz-supervisor/demo/?lang=en) · [Français](https://n8.lu/apps/quartz-supervisor/demo/?lang=fr) · [Deutsch](https://n8.lu/apps/quartz-supervisor/demo/?lang=de) · [Lëtzebuergesch](https://n8.lu/apps/quartz-supervisor/demo/?lang=lb)

This small static example shows two fictional APIs and six jobs. It runs in one browser tab, without credentials, scheduler connections, API requests or persistent changes. For real jobs, SignalR updates and permission checks, [run the .NET examples](../QuickStart/README.md).

1. Choose **orders** and **Failed**. Open a failed **send-invoices** execution and select **Retry**.
2. Select a chart interval to inspect its activity. Switch to **p95** to look at the duration of finished jobs.
3. Put one API on standby. Switch to the other API to see its jobs continue.
4. Use the reset button or reload to restore the initial state.

## Five-minute operator exercise

1. **Minute 1 · Diagnose.** In this simulation, select **orders**, then **Failed**. Open **send-invoices** and read the missing-order-number message. **Retry** simulates correcting the record in this tab. It never submits a command to an API.
2. **Minute 2 · Observe.** Run the [local .NET example](../QuickStart/README.md) with `dotnet QuartzSupervisor.Demo.dll demo en`. In **Overview**, select the failed count beside **5m** to open the corresponding list. Select **Failed in 24h** to widen the search independently of the chart. The example records data only while it is running.
3. **Minute 3 · Decide.** Open **validation-example** after its deliberate failure. Choose **Prepare a new run** to review the job. Inspect current settings, running work and previous effects before confirming. This example always fails. For a successful test, use **daily-summary** under **Jobs** and watch its progress. Stop the example with **Ctrl+C**.
4. **Minute 4 · Check access.** Run `dotnet QuartzSupervisor.Demo.dll multi en`. The two APIs expose identically named schedulers. Open **orders** to inspect the read-only example. The example deliberately restricts operations on this service.
5. **Minute 5 · Verify isolation.** In the local **stock** example, put the scheduler on standby. Check that **orders** is still running. Restart **stock** and confirm its state. Stop the examples with **Ctrl+C**. Keep these anonymous examples on loopback.

## Run offline

[Download the RC1 offline demo](https://github.com/nathan5580/QuartzSupervisor/releases/download/v1.0.0-rc.1/QuartzSupervisor-Playground.zip). Extract all its files into one directory and open `index.html`. The two external links lead to the project page and source repository.

To build it locally, run `python3 scripts/package-playground.py` from the repository root. Open `artifacts/playground/index.html` or serve the entire output directory on a static host. The build reuses the dashboard styles, icons, fonts, licenses and translations. Test with `node --test Tests/Browser/playground.test.mjs` after installing the [browser dependencies](../../CONTRIBUTING.md).
