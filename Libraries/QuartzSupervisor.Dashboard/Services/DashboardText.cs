using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace QuartzSupervisor.Dashboard.Services;

/// <summary>Dashboard-only resources. Never change the host culture or translate data from the scheduler.</summary>
internal sealed class DashboardText
{
    private static readonly Dictionary<string, string[]> _translations = Load();
    private readonly int _column;
    internal string Language { get; }
    internal string Profile { get; }
    internal CultureInfo Culture { get; }
    internal static IReadOnlyDictionary<string, string[]> Catalog => _translations;

    public DashboardText(DashboardContext context, IHttpContextAccessor http)
    {
        var request = http.HttpContext?.Request;
        var user = http.HttpContext?.User;
        var subject = user?.FindFirst(ClaimTypes.NameIdentifier) ?? user?.FindFirst("sub") ?? user?.FindFirst(ClaimTypes.Name);
        var scope = string.Join('\n', context.RootPath, subject?.Issuer, subject?.Value, user?.Identity?.AuthenticationType);
        Profile = "qs-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope)))[..24];
        var chosen = request?.Cookies[Profile + "-lang"];
        var fallback = context.Brand.Language;
        if (fallback == "auto")
        {
            var preferred = request?.GetTypedHeaders().AcceptLanguage?.Where(l => l.Quality is null or > 0)
                .OrderByDescending(l => l.Quality ?? 1).Select(l => l.Value.ToString().Split('-')[0].ToLowerInvariant());
            fallback = preferred?.FirstOrDefault(DashboardBranding.IsLanguage) ?? "en";
        }
        Language = DashboardBranding.IsLanguage(chosen) ? chosen! : fallback;
        Culture = CultureInfo.GetCultureInfo(Language == "en" ? "en-GB" : Language + "-LU");
        _column = Language switch { "fr" => 0, "de" => 1, "lb" => 2, _ => -1 };
    }

    private static Dictionary<string, string[]> Load()
    {
        using var stream = typeof(DashboardText).Assembly.GetManifestResourceStream("QuartzSupervisor.Translations.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, string[]>>(stream)!;
    }

    public string this[string label] => _column >= 0 && _translations.TryGetValue(label, out var words) ? words[_column] : label;

    internal string SchedulerState(string state) => Language == "en" ? state : state switch
    {
        "Running" => this["Active"],
        "Standby" => this["On standby"],
        _ => this[state]
    };

    internal bool Singular(long count) => count == 1 || Language == "fr" && count == 0;

    internal string Amount(string label, long count)
    {
        if (Language == "en") return count == 1 && label == "runs" ? "run" : label;
        return this[Singular(count) ? label + " one" : label];
    }

    internal string History(string text)
    {
        if (Language == "en") return text;
        const string prefix = "Native Quartz history · ";
        const string middle = " default retention · up to ";
        const string suffix = " entries per scheduler. In-memory history clears on restart.";
        if (!text.StartsWith(prefix, StringComparison.Ordinal) || !text.EndsWith(suffix, StringComparison.Ordinal)) return this[text];
        var values = text[prefix.Length..^suffix.Length].Split(middle, StringSplitOptions.None);
        return values.Length == 2 ? Format(prefix + "{0}" + middle + "{1}" + suffix, values[0], values[1]) : text;
    }

    internal string Incident(QuartzSupervisor.Integration.SupervisorAlert alert)
    {
        if (alert.Kind == QuartzSupervisor.Integration.AlertKind.Failures && Language != "en")
        {
            if (alert.Summary == "1 consecutive failures observed.") return this[alert.Summary];
            if (int.TryParse(alert.Summary.Split(' ')[0], out int count)) return Format("{0} consecutive failures observed.", count);
        }
        return this[alert.Summary];
    }

    internal string Format(string label, params object?[] values) => string.Format(Culture, this[label], values);
}
