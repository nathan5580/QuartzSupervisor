using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using QuartzSupervisor.Dashboard.Services;
using QuartzSupervisor.Integration;
using Xunit;

namespace QuartzSupervisor.Tests;

public sealed class IncidentCoverageTests
{
    private static AlertLedger Engine(AlertOptions rules)
    {
        var config = Options.Create(new SchedulerDashboardOptions { Alerts = rules });
        return new(config, new(config, NullLogger<SupervisorRecorder>.Instance), NullLogger<AlertLedger>.Instance);
    }

    [Fact]
    public async Task Partial_read_never_carries_over_a_revoked_scheduler_or_reports_a_recovery()
    {
        var now = DateTimeOffset.UtcNow;
        var blocked = new HashSet<string>();
        Task<AlertSnapshot> Read(string name, CancellationToken _)
        {
            if (blocked.Contains(name)) throw new UnauthorizedAccessException();
            return Task.FromResult(new AlertSnapshot([new("same", name, AlertKind.Offline, null, "", now)], false, now));
        }
        string[] names = ["stock/Billing", "orders/Billing"];
        var full = await IncidentReport.ReadAsync(names, Read, default);
        Assert.False(full.Partial);
        Assert.Equal(2, full.Items.Length);
        blocked.Add(names[0]);
        var partial = await IncidentReport.ReadAsync(names, Read, default);
        Assert.True(partial.Partial);
        Assert.Equal(names[1], Assert.Single(partial.Items).Scheduler);
        Assert.DoesNotContain("stock", JsonSerializer.Serialize(partial));
        blocked.Add(names[1]);
        var unknown = await IncidentReport.ReadAsync(names, Read, default);
        Assert.Equal(2, unknown.Unavailable);
        Assert.True(unknown.Partial);
        Assert.Empty(unknown.Items);
        blocked.Clear();
        Assert.False((await IncidentReport.ReadAsync(names, Read, default)).Partial);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => IncidentReport.ReadAsync(names, Read, new(true)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Alert_destination_uses_structured_keys_or_a_redacted_time_range(bool showNames)
    {
        var now = DateTimeOffset.UtcNow;
        var ledger = Engine(new() { Enabled = true, IncludeTargetNames = showNames, Misfires = true, ConsecutiveFailures = 1 });
        ledger.Misfire("A/jobs", "a / b", "trigger/key", now);
        var failure = new DashboardExecution("run1", "A/jobs", "a / b", "group/1", now.AddSeconds(-1), now, true);
        ledger.Observe(new("A/jobs", "Running", [failure], [], 1, true), now);
        Assert.Empty(ledger.Read("B/jobs"));
        var items = ledger.Read("A/jobs");
        Assert.Equal(2, items.Count);
        foreach (var alert in items)
        {
            var (page, query) = IncidentReport.Destination(alert);
            Assert.DoesNotContain("Resource", JsonSerializer.Serialize(alert));
            if (showNames)
            {
                var job = alert.Kind == AlertKind.Failures;
                Assert.Equal(job ? "job" : "trigger", page);
                Assert.Equal(job ? "a / b" : "trigger/key", query["name"]);
                Assert.Equal(job ? "group/1" : "a / b", query["group"]);
            }
            else
            {
                Assert.Null(alert.Resource);
                Assert.Equal("timeline", page);
                Assert.Equal(["from", "to"], query.Keys.ToArray());
                Assert.Equal(now.AddMinutes(-15), DateTimeOffset.Parse(query["from"]!));
            }
        }
    }

    [Fact]
    public void Older_pages_do_not_disable_rules_when_the_required_window_is_covered()
    {
        var now = DateTimeOffset.UtcNow;
        var ledger = Engine(new() { Enabled = true, ConsecutiveFailures = 1, Window = TimeSpan.FromMinutes(5) });
        var current = new DashboardExecution("first", "main", "daily", "g", now.AddSeconds(-1), now, true);
        var earlier = current with { Id = "past", StartedUtc = now.AddHours(-1), CompletedUtc = now.AddMinutes(-59) };
        ledger.Observe(new("main", "Running", [current, earlier], [], 1, true, true), now);
        var state = ledger.Snapshot("main");
        Assert.True(Assert.Single(state.Items).Active);
        Assert.False(state.Partial);
        ledger.Availability("main", false, now);
        Assert.True(ledger.Snapshot("main").Partial);
    }

    [Fact]
    public void Truncated_window_cannot_prove_absence_or_clear_an_existing_failure()
    {
        var rules = new AlertOptions { Enabled = true, ConsecutiveFailures = 1, ErrorRatePercent = 40, MinimumRuns = 1 }
            .WatchJob("test", "g", "invoice", TimeSpan.FromMinutes(1));
        var ledger = Engine(rules);
        var now = DateTimeOffset.UtcNow;
        var failed = new DashboardExecution("first", "test", "invoice", "g", now.AddSeconds(-1), now, true);
        ledger.Observe(new("test", "Running", [failed], [], 1, true), now);
        var next = now.AddMinutes(2);
        var burst = Enumerable.Range(1, 501).Select(i => new DashboardExecution(i.ToString(), "test",
            i == 501 ? "invoice" : "other", "g", next.AddSeconds(-1), next, false)).ToArray();
        ledger.Observe(new("test", "Running", burst.Take(500).ToArray(), [], 1, true, true), next);
        var incomplete = ledger.Snapshot("test");
        Assert.True(incomplete.Partial);
        Assert.All(incomplete.Items, a => Assert.True(a.Active));
        Assert.DoesNotContain(incomplete.Items, a => a.Kind == AlertKind.Missing);
        Assert.Contains(incomplete.Items, a => a.Kind == AlertKind.Failures);
        Assert.Contains(incomplete.Items, a => a.Kind == AlertKind.ErrorRate);
        ledger.Observe(new("test", "Running", [burst.Last()], [], 1, true), next);
        var full = ledger.Snapshot("test");
        Assert.False(full.Partial);
        Assert.All(full.Items, a => Assert.False(a.Active));
    }
}
