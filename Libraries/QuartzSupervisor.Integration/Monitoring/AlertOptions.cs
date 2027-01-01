using System.Net;
using System.Net.Mail;

namespace QuartzSupervisor.Integration;

public enum AlertKind { Offline, Standby, Failures, ErrorRate, Duration, Slow, Missing, Misfire, Capacity }
public enum WebhookFormat { Json, Slack, Teams, Discord }

public sealed record SupervisorAlert(string Id, string Scheduler, AlertKind Kind, string? Target, string Summary,
    DateTimeOffset OpenedUtc, DateTimeOffset? ResolvedUtc = null)
{
    // Only the in-process UI can use this structured key. It is never sent to destinations.
    internal DashboardKey? Resource { get; init; }
    public bool Active => ResolvedUtc is null;
}

public sealed record ExpectedJob(string Scheduler, string Group, string Job, TimeSpan MaximumSilence);

public interface IAlertDestination
{
    Task SendAsync(SupervisorAlert alert, CancellationToken cancellationToken);
}

/// <summary>Rules run on the server, independently of browser sessions. No destinations are configured by default.</summary>
public sealed class AlertOptions
{
    public bool Enabled { get; set; }
    public int ConsecutiveFailures { get; set; } = 3;
    public TimeSpan? MaxDuration { get; set; }
    public double? DurationMultiplier { get; set; }
    public bool Offline { get; set; } = true;
    public bool Standby { get; set; }
    public bool Misfires { get; set; }
    public bool Recovery { get; set; } = true;
    public TimeSpan? Saturation { get; set; }
    public double? ErrorRatePercent { get; set; }
    public int MinimumRuns { get; set; } = 10;
    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(15);
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(15);
    public TimeSpan Cooldown { get; set; } = TimeSpan.FromMinutes(5);
    public TimeOnly? QuietStartUtc { get; set; }
    public TimeOnly? QuietEndUtc { get; set; }
    public bool IncludeTargetNames { get; set; } = true;
    public List<ExpectedJob> Expected { get; } = [];
    internal List<IAlertDestination> Destinations { get; } = [];

    public AlertOptions OnConsecutiveFailures(int count) { ConsecutiveFailures = count; return this; }
    public AlertOptions OnDurationExceeded(TimeSpan duration) { MaxDuration = duration; return this; }
    public AlertOptions OnSchedulerOffline(bool enabled = true) { Offline = enabled; return this; }
    public AlertOptions NotifyOnRecovery(bool enabled = true) { Recovery = enabled; return this; }
    public AlertOptions WatchJob(string scheduler, string group, string job, TimeSpan maximumSilence)
    {
        Expected.Add(new(scheduler, group, job, maximumSilence));
        return this;
    }
    public AlertOptions SendTo(IAlertDestination destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        Destinations.Add(destination);
        return this;
    }

    /// <summary>Supply an endpoint from server-side secret storage. HTTPS only, except for loopback fixtures.</summary>
    public AlertOptions Webhook(string address, WebhookFormat format = WebhookFormat.Json)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback)
            || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || !Enum.IsDefined(format))
            throw new ArgumentException("Supply an HTTPS webhook endpoint.", nameof(address));
        return SendTo(new AlertWebhook(uri, format));
    }

    /// <summary>Use a STARTTLS relay. Hosts with a mail service can instead register IAlertDestination.</summary>
    public AlertOptions Email(string host, string sender, string recipient, NetworkCredential? credentials = null, int port = 587)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        return SendTo(new AlertEmail(host, port, new(sender), new(recipient), credentials));
    }

    internal bool IsQuiet(DateTimeOffset utc)
    {
        if (QuietStartUtc is not { } from || QuietEndUtc is not { } until) return false;
        var time = TimeOnly.FromDateTime(utc.UtcDateTime);
        return from <= until ? time >= from && time < until : time >= from || time < until;
    }

    internal bool Valid() => ConsecutiveFailures is >= 0 and <= 500 && MinimumRuns is >= 1 and <= 500
        && Interval >= TimeSpan.FromSeconds(1) && Interval <= TimeSpan.FromHours(1)
        && Window > TimeSpan.Zero && Window <= TimeSpan.FromDays(31)
        && Cooldown >= TimeSpan.Zero && (QuietStartUtc is null) == (QuietEndUtc is null)
        && (MaxDuration is null || MaxDuration > TimeSpan.Zero)
        && (DurationMultiplier is null or > 1 and <= 1000)
        && (Saturation is null || Saturation >= TimeSpan.Zero)
        && (ErrorRatePercent is null or > 0 and <= 100)
        && Expected.All(e => e.MaximumSilence > TimeSpan.Zero && !string.IsNullOrWhiteSpace(e.Scheduler)
            && !string.IsNullOrWhiteSpace(e.Job) && !string.IsNullOrWhiteSpace(e.Group));
}

internal sealed class AlertWebhook(Uri uri, WebhookFormat format) : IAlertDestination
{
    internal string Channel => format.ToString();
    // Do not pass webhook URLs (which may themselves be secrets) through host HttpClient logging.
    private static readonly HttpClient _client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 32768 };

    internal static string Text(SupervisorAlert alert)
    {
        var label = $"{(alert.Active ? "Open" : "Resolved")} · {alert.Scheduler} · {alert.Kind} · {alert.Target} · {alert.Summary}";
        return new string(label.Where(c => !char.IsControl(c)).Take(1500).ToArray()).Replace('@', '＠').Replace('<', '‹').Replace('>', '›');
    }

    public async Task SendAsync(SupervisorAlert alert, CancellationToken cancellationToken)
    {
        var text = Text(alert);
        object payload = format switch
        {
            WebhookFormat.Discord => new { content = text, allowed_mentions = new { parse = Array.Empty<string>() } },
            WebhookFormat.Slack => new { text, mrkdwn = false, unfurl_links = false, unfurl_media = false },
            WebhookFormat.Teams => new
            {
                type = "message",
                attachments = new[] { new
                {
                    contentType = "application/vnd.microsoft.card.adaptive",
                    content = new { type = "AdaptiveCard", version = "1.4", body = new[] { new { type = "TextBlock", text, wrap = true } } }
                } }
            },
            _ => alert
        };
        using var response = await _client.PostAsJsonAsync(uri, payload, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }
}

internal sealed class AlertEmail(string host, int port, MailAddress sender, MailAddress recipient, NetworkCredential? credentials) : IAlertDestination
{
    public async Task SendAsync(SupervisorAlert alert, CancellationToken cancellationToken)
    {
        using var mail = new MailMessage(sender, recipient)
        {
            Subject = $"Quartz Supervisor · {alert.Kind} · {(alert.Active ? "Open" : "Resolved")}",
            Body = AlertWebhook.Text(alert)
        };
        using var relay = new SmtpClient(host, port) { EnableSsl = true, Credentials = credentials };
        await relay.SendMailAsync(mail, cancellationToken).ConfigureAwait(false);
    }
}
