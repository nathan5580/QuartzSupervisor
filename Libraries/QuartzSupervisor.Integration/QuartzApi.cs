namespace QuartzSupervisor.Integration;

/// <summary>A trusted server-side connection. Its name is also the prefix used in links, policies and audit logs.</summary>
public sealed class QuartzApi
{
    public QuartzApi(string name, string? baseAddress = null, params string[] schedulers)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Length > 64 || name is "." or ".." || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_' and not '.'))
            throw new ArgumentException("Use a short API name containing letters, digits, dots, hyphens or underscores.", nameof(name));
        Name = name;
        if (baseAddress is not null)
        {
            if (!Uri.TryCreate(baseAddress, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
                || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
                throw new ArgumentException("Use an absolute HTTP(S) API address without credentials, query or fragment.", nameof(baseAddress));
            BaseAddress = new Uri(uri.AbsoluteUri.TrimEnd('/') + "/");
        }

        ArgumentNullException.ThrowIfNull(schedulers);
        if (schedulers.Any(s => s is null || s.Split('/') is not { Length: <= 2 } parts || !parts.All(ValidName)) || schedulers.Distinct(StringComparer.Ordinal).Count() != schedulers.Length)
            throw new ArgumentException("Supply distinct, non-empty scheduler names that are valid HTTP path segments.", nameof(schedulers));
        Schedulers = Array.AsReadOnly(schedulers.ToArray());
    }

    public string Name { get; }
    public Uri? BaseAddress { get; }
    public string ClientName => BaseAddress is null ? Name : "QuartzSupervisor:" + Name;
    public IReadOnlyList<string> Schedulers { get; }
    public bool ReadOnly { get; set; }
    public string? Environment { get; set; }
    public bool Events { get; set; } = true;

    internal static bool ValidName(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 400
        && value is not "." and not ".." && !value.Any(c => char.IsControl(c) || c is '/' or '\\');

    internal string Key(string schedulerName) => Name + "/" + schedulerName;
    public bool Contains(string key) => key.StartsWith(Name + "/", StringComparison.Ordinal);
}
