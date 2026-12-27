# Quartz Supervisor in your browser

[Try the simulation](https://n8.lu/apps/quartz-supervisor/demo/?lang=en) · [Français](https://n8.lu/apps/quartz-supervisor/demo/?lang=fr) · [Deutsch](https://n8.lu/apps/quartz-supervisor/demo/?lang=de) · [Lëtzebuergesch](https://n8.lu/apps/quartz-supervisor/demo/?lang=lb)

This small static example shows two fictional APIs and six jobs. It runs in one browser tab, without credentials, scheduler connections, API requests or persistent changes. For real jobs, SignalR updates and permission checks, [run the .NET examples](../QuickStart/README.md).

1. Choose **orders** and **Failed**. Open a failed **send-invoices** execution and select **Retry**.
2. Select a chart interval to inspect its activity. Switch to **p95** to look at the duration of finished jobs.
3. Put one API on standby. Switch to the other API to see its jobs continue.
4. Use the reset button or reload to restore the initial state.

## Run offline

Download the **QuartzSupervisor-Playground** artifact from a successful [main build](https://github.com/nathan5580/QuartzSupervisor/actions/workflows/ci.yml?query=branch%3Amain+is%3Asuccess). Extract all its files into one directory and open `index.html`. The two external links lead to the project page and source repository.

To build it locally, run `python3 scripts/package-playground.py` from the repository root. Open `artifacts/playground/index.html` or serve the entire output directory on a static host. The build reuses the dashboard styles, icons, fonts, licenses and translations. Test with `node --test Tests/Browser/playground.test.mjs` after installing the [browser dependencies](../../CONTRIBUTING.md).
