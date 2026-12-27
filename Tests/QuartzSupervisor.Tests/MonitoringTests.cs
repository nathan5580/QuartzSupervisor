using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Quartz;
using QuartzSupervisor.Dashboard;
using QuartzSupervisor.Integration;
using Xunit;

namespace QuartzSupervisor.Tests;

public sealed class MonitoringTests
{
    private static AlertLedger Engine(AlertOptions rules)
    {
        var config = Options.Create(new SchedulerDashboardOptions { Alerts = rules });
        return new(config, new(config, NullLogger<SupervisorRecorder>.Instance), NullLogger<AlertLedger>.Instance);
    }

    private static DashboardExecution Run(DateTimeOffset now, bool failed, int seconds = 1) =>
        new(Guid.NewGuid().ToString(), "main", "sync", "jobs", now.AddSeconds(-seconds), now, failed);

    [Fact]
    public void Alert_fires_once_recovers_and_honors_quiet_hours_across_midnight()
    {
        var rules = new AlertOptions { Enabled = true, IncludeTargetNames = false, QuietStartUtc = new(23, 0), QuietEndUtc = new(6, 0) };
        var ledger = Engine(rules);
        var now = new DateTimeOffset(2026, 6, 24, 5, 59, 0, TimeSpan.Zero);
        var outage = new Observation("main", "Running", [Run(now, true), Run(now, true), Run(now, true)], [], 2, true);
        ledger.Observe(outage, now);
        Assert.True(Assert.Single(ledger.Read("main")).Active);
        Assert.Empty(ledger.Read("other"));
        Assert.False(ledger.Notifications.Reader.TryRead(out _));
        now = now.AddMinutes(1);
        ledger.Observe(outage, now);
        ledger.Observe(outage, now);
        Assert.True(ledger.Notifications.Reader.TryRead(out var notification));
        Assert.Null(notification.Target);
        Assert.False(ledger.Notifications.Reader.TryRead(out _));
        ledger.Observe(outage with { Finished = [Run(now, false)] }, now);
        Assert.True(ledger.Notifications.Reader.TryRead(out var recovery));
        Assert.Equal(notification.Id, recovery.Id);
        Assert.False(recovery.Active);
        ledger.Observe(outage, now.AddMinutes(1));
        Assert.False(ledger.Notifications.Reader.TryRead(out _));
        ledger.Observe(outage, now.AddMinutes(6));
        Assert.True(ledger.Notifications.Reader.TryRead(out var another));
        Assert.NotEqual(recovery.Id, another.Id);
    }

    [Fact]
    public void Independent_conditions_do_not_report_unknown_history_as_success()
    {
        var rules = new AlertOptions
        {
            Enabled = true,
            MaxDuration = TimeSpan.FromSeconds(1),
            Standby = true,
            Saturation = TimeSpan.FromSeconds(3),
            DurationMultiplier = 2,
            ErrorRatePercent = 10,
            MinimumRuns = 5,
            Misfires = true
        }.WatchJob("main", "jobs", "missing", TimeSpan.FromMinutes(1));
        var ledger = Engine(rules);
        var now = DateTimeOffset.UtcNow;
        var slow = Run(now, true, 10);
        var prior = Enumerable.Range(1, 5).Select(i => Run(now.AddSeconds(-i), false));
        var snapshot = new Observation("main", "Standby", [slow, .. prior],
            [Run(now, false, 30) with { CompletedUtc = null, Status = "Running" }], 1, true);
        ledger.Observe(snapshot, now);
        ledger.Observe(snapshot, now.AddMinutes(2));
        ledger.Misfire("main", "reports", "tick", now);
        ledger.Availability("main", false, now);
        var active = ledger.Read("main").Select(a => a.Kind).ToHashSet();
        Assert.True(active.SetEquals([AlertKind.Offline, AlertKind.Standby, AlertKind.ErrorRate, AlertKind.Duration,
            AlertKind.Capacity, AlertKind.Missing, AlertKind.Slow, AlertKind.Misfire]));
        ledger.Observe(snapshot with { Finished = [], Running = [], HistoryAvailable = false }, now.AddMinutes(3));
        Assert.Contains(ledger.Read("main"), a => a.Kind == AlertKind.ErrorRate && a.Active);
        Assert.Contains(ledger.Read("main"), a => a.Kind == AlertKind.Offline && !a.Active);
    }

    [Fact]
    public async Task Sampler_detects_real_scheduler_standby_and_recovery_without_browser_login()
    {
        var receiver = new Receiver();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddQuartz(q => q.ConfigureScheduler(s => s.InstanceName = "watch"));
        builder.Services.AddQuartzHostedService();
        builder.Services.AddQuartzSupervisor(o => o.Alerts(a =>
        {
            a.Interval = TimeSpan.FromSeconds(1);
            a.Standby = true;
            a.SendTo(receiver);
        }));
        await using var app = builder.Build();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        var ct = limit.Token;
        await app.StartAsync(ct);
        var scheduler = await app.Services.GetRequiredService<ISchedulerFactory>().GetScheduler(ct);
        while ((await scheduler.GetStatus(ct)).ToString() != "Running") await Task.Delay(50, ct);
        await scheduler.Standby(ct);
        while (receiver.Events.IsEmpty) await Task.Delay(50, ct);
        var first = Assert.Single(receiver.Events);
        Assert.Equal(AlertKind.Standby, first.Kind);
        Assert.True(first.Active);
        await scheduler.Start(ct);
        while (receiver.Events.Count < 2) await Task.Delay(50, ct);
        Assert.False(receiver.Events.Last().Active);
        await using var scope = app.Services.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<ISchedulerDashboardQueries>();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => queries.GetAlertsAsync("watch", ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => queries.GetArchiveAsync(
            new("watch", RecordKind.Audit, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow), ct));
        await app.StopAsync(ct);
    }

    [Fact]
    public async Task Webhooks_have_provider_specific_payloads_and_never_follow_redirects()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        var captured = new ConcurrentQueue<JsonElement>();
        app.MapPost("/receive", async (HttpContext http) =>
        {
            captured.Enqueue(await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body));
            return Results.NoContent();
        });
        app.MapPost("/redirect", () => Results.Redirect("/receive", preserveMethod: true));
        await app.StartAsync();
        var url = app.Urls.Single();
        var options = new AlertOptions();
        Assert.Throws<ArgumentException>(() => options.Webhook("http://hooks.example/"));
        var alert = new SupervisorAlert("demo", "main", AlertKind.Failures, "@everyone <@1234>", "Test", DateTimeOffset.UtcNow);
        foreach (var format in Enum.GetValues<WebhookFormat>())
            await options.Webhook(url + "/receive", format).Destinations.Last().SendAsync(alert, default);
        await Assert.ThrowsAsync<HttpRequestException>(() => options.Webhook(url + "/redirect").Destinations.Last().SendAsync(alert, default));
        Assert.Equal(4, captured.Count);
        var all = captured.ToArray();
        Assert.Equal("demo", all[0].GetProperty("id").GetString());
        Assert.False(all[1].GetProperty("mrkdwn").GetBoolean());
        Assert.DoesNotContain("@everyone", all[1].GetProperty("text").GetString());
        Assert.Equal("AdaptiveCard", all[2].GetProperty("attachments")[0].GetProperty("content").GetProperty("type").GetString());
        Assert.Equal(0, all[3].GetProperty("allowed_mentions").GetProperty("parse").GetArrayLength());
        await app.StopAsync();
    }

    private sealed class Receiver : IAlertDestination
    {
        public ConcurrentQueue<SupervisorAlert> Events { get; } = new();
        public Task SendAsync(SupervisorAlert alert, CancellationToken cancellationToken)
        {
            Events.Enqueue(alert);
            return Task.CompletedTask;
        }
    }
}
