# Performance and live updates

## What the overview reads

The dashboard rechecks access for every request. It reads the current scheduler state, the number of jobs and a projection of Quartz trigger headers. The five earliest eligible starts can be on any page. The job view uses the same headers to count schedules and determine each job's state. History and active executions are read separately.

For **local** Quartz 4 schedulers with live updates, simultaneous readers can reuse a header index for one second. A scheduler event or dashboard command invalidates it. Replacing the scheduler with a different instance also replaces its index. The index never stores job parameters, credentials, exception details, logs or the result of an authorization check.

The cache applies to 500–100,000 triggers and retains up to 100,000 rows across 64 local scheduler slots. Filtered trigger pages still go through Quartz. Remote clients and the Quartz 3 connector never share this index. A change made on another cluster node may first become visible on the next uncached read. Set the duration to zero for a fresh read on every request.

```csharp
builder.Services.AddQuartzSupervisor(options =>
{
    options.Management.InventoryCacheDuration = TimeSpan.Zero;
});
```

With configuration binding, set `Dashboard:InventoryCacheDuration` to `"00:00:00"`. Valid values range from zero to ten seconds.

## Reproduce the checks

Use the repository SDK, a Release build, Node.js 24 and the browser dependencies in [Contributing](../CONTRIBUTING.md). The benchmark creates a new in-memory scheduler with non-firing jobs. The earliest trigger is deliberately on the last page. Every query checks its result.

```sh
dotnet build Tests/Performance -c Release
dotnet Tests/Performance/bin/Release/net11.0/Performance.dll --jobs 10000 --triggers 5 --iterations 25
dotnet Tests/Performance/bin/Release/net11.0/Performance.dll --jobs 10000 --triggers 5 --iterations 25 --no-cache
node Tests/Browser/load.mjs 200 10000
```

The last command starts an isolated loopback host. Each Chromium frame creates a real Blazor circuit over its own WebSocket. The script refuses arbitrary URLs. It confirms standby, restarts the scheduler, checks every view, closes Chromium, waits for all circuits to be disposed and stops the server. It fails on reconnects, script errors or unreadable assets. CI exercises a smaller set on each build.

## One local measurement

Development build of 0.9, Apple M5, 32 GB, macOS arm64, .NET SDK 11.0.101, runtime 11.0.1 and Quartz 4.10.1. The table shows synchronous sequences of 25 measured queries following one first call per operation. Times are milliseconds. Allocations are process-wide averages over each sequence and can include unrelated work in that process.

| Operation | Default p50 | Default p95 | Reuse off p50 | Reuse off p95 | Bytes per call, default / off |
| --- | ---: | ---: | ---: | ---: | ---: |
| Overview | 0.001 | 0.018 | 45.572 | 115.787 | 810 / 13,811,673 |
| First 50 jobs | 8.995 | 13.696 | 27.351 | 54.562 | 296,684 / 24,146,444 |
| Last 50 triggers | 0.001 | 0.008 | 16.309 | 43.011 | 1,090 / 3,165,198 |
| Name search | 4.974 | 8.220 | 4.254 | 6.195 | 1,762 / 1,658 |

The first overview call took 112 ms with indexing and 98 ms with reuse off. The remaining reads could use the warm index. Managed memory after collection was approximately 57 MB with indexing and 49 MB without. Search always queries Quartz. The small differences in its two sequences are normal run-to-run variation.

In a separate browser run with the same 10,000 jobs and 50,000 triggers, **200 circuits** connected over 200 sockets in 26.08 seconds in batches of 20. The last view reflected standby 1.44 seconds after confirmation and the return to running after 1.00 second. All 200 circuits were disposed in 5.01 seconds with a five-second retention period configured only in the test host.

These are observations on a single machine. Frames shared browsers and used five pages. Network latency, real sign-ins, persistent stores, active jobs, event frequency and the configured disconnect retention policy all affect capacity. Test with your own traffic before setting operational targets.
