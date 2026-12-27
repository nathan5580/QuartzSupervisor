using System.Globalization;

namespace QuartzSupervisor.Dashboard;

/// <summary>Optional presentation defaults. Image URLs are host-relative, including on PathBase deployments.</summary>
public sealed class DashboardBranding
{
    public string Title { get; set; } = "Quartz Supervisor";
    public string? Logo { get; set; }
    public string? Favicon { get; set; }
    public string? PrimaryColor { get; set; }
    public bool ShowPoweredBy { get; set; } = true;
    public bool ShowGrid { get; set; } = true;
    public string Theme { get; set; } = "system";
    public bool Compact { get; set; }
    public string Language { get; set; } = "en";
    public Dictionary<string, string> Links { get; } = new(StringComparer.Ordinal);

    internal static bool IsLanguage(string? language) => language is "en" or "fr" or "de" or "lb";

    private static bool IsLocal(string path) => path is { Length: > 0 and <= 256 } && path[0] == '/'
        && !path.Contains("//", StringComparison.Ordinal) && !path.Split('/').Any(s => s is "." or "..")
        && path.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '-' or '_');

    internal void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Title);
        if (Logo is not null && !IsLocal(Logo) || Favicon is not null && !IsLocal(Favicon))
            throw new ArgumentException("Use an application-relative image path such as /images/brand.svg.");
        if (PrimaryColor is { } color && (color.Length != 7 || color[0] != '#' || color.Skip(1).Any(c => !char.IsAsciiHexDigit(c))))
            throw new ArgumentException("PrimaryColor must be a six-digit hex color such as #164E63.");
        if (Theme is not ("light" or "dark" or "system")) throw new ArgumentException("Choose light, dark or system.");
        if (!IsLanguage(Language) && Language != "auto") throw new ArgumentException("Choose en, fr, de, lb or auto.");
        if (Links.Count > 8) throw new ArgumentException("Use at most eight application links.");
        foreach (var (name, value) in Links)
            if (string.IsNullOrWhiteSpace(name) || name.Length > 60 || name.Any(char.IsControl) ||
                string.IsNullOrWhiteSpace(value) || !IsLocal(value) && (!Uri.TryCreate(value, UriKind.Absolute, out var url)
                    || url.Scheme != Uri.UriSchemeHttps || url.UserInfo.Length != 0))
                throw new ArgumentException("Supply a short link name and a local path or HTTPS URL.");
    }

    // Only canonical hex strings derived from bytes are emitted in the stylesheet.
    internal string? Palette()
    {
        if (PrimaryColor is null) return null;
        var rgb = Convert.FromHexString(PrimaryColor.AsSpan(1));
        string Rules(bool dark)
        {
            var accent = AccessibleColor(rgb, dark);
            var hover = AccessibleColor(rgb, dark, 0.18);
            string soft = dark ? "#17242c" : "#fcfdfc";
            string text = dark ? "#101820" : "#fff";
            return $"--accent:{accent};--accent-hover:{hover};--accent-soft:color-mix(in srgb,{accent} 9%,{soft});" +
                $"--accent-contrast:{text};--button:{accent};--button-text:{text};--focus:{accent};";
        }
        return $":root[data-theme=light]{{{Rules(false)}}}:root[data-theme=dark]{{{Rules(true)}}}";
    }

    internal static string AccessibleColor(byte[] rgb, bool dark, double shift = 0)
    {
        static double Linear(int value) => value / 255d <= .04045 ? value / 3294.6 : Math.Pow((value / 255d + .055) / 1.055, 2.4);
        int target = dark ? 255 : 0;
        for (int step = 0; step <= 100; step++)
        {
            int Channel(int value) => (int)Math.Round(value + (target - value) * step / 100d);
            int r = Channel(rgb[0]), g = Channel(rgb[1]), b = Channel(rgb[2]);
            var luminance = .2126 * Linear(r) + .7152 * Linear(g) + .0722 * Linear(b);
            if (dark ? luminance >= .39 + shift : luminance <= .11 * (1 - 2 * shift))
                return string.Create(CultureInfo.InvariantCulture, $"#{r:X2}{g:X2}{b:X2}");
        }
        return dark ? "#FFFFFF" : "#000000";
    }
}
