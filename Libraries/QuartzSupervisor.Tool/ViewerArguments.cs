using System.Reflection;

internal static class ViewerArguments
{
    internal const string Usage = """
        Quartz Supervisor · local Quartz.NET viewer

          quartz-supervisor --demo
          quartz-supervisor --api https://example.test/quartz-api
          quartz-supervisor --api orders=https://orders.test/quartz-api --api eu=https://eu.test/quartz-api
          quartz-supervisor --config ./viewer.json --language fr --port 5210

          --demo            Local jobs in memory, isolated from all external APIs
          --api [name=]URL  Repeat with distinct names to connect multiple APIs
          --config FILE     Explicit viewer JSON file
          --port NUMBER     HTTP port on 127.0.0.1 (default 5210, 0 selects a free port)
          --path PATH       Dashboard path (default /quartz-supervisor)
          --title NAME      Display title
          --language CODE   en, fr, de, lb or auto
          --allow-control   Enable remote operations on loopback only, no administration
          --version         Show version and exit

        For the default API use QS_TOKEN or QS_TOKENFILE. For named APIs use
        QS_APIS__orders__TOKEN or QS_APIS__orders__TOKENFILE. Never put tokens on the command line.
        """;

    internal static string Version => typeof(ViewerArguments).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
        .InformationalVersion.Split('+')[0] ?? "development";

    internal static IConfiguration Parse(string[] args, bool legacy)
    {
        var overrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? configPath = null;
        int unnamed = 0;
        for (int i = 0; i < args.Length; i++)
        {
            var option = args[i].Split('=', 2);
            if (!option[0].StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException("Expected an option starting with --.");
            var key = option[0][2..];
            string ReadValue()
            {
                if (option.Length == 2) return option[1];
                if (i + 1 == args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException("Missing option value. See --help.");
                return args[++i];
            }
            switch (key.ToLowerInvariant())
            {
                case "config":
                    configPath = Path.GetFullPath(ReadValue());
                    break;
                case "api":
                    var api = ReadValue().Split('=', 2);
                    var name = api.Length == 2 ? api[0] : ++unnamed == 1 ? "api" : "api" + unnamed;
                    if (name.Length == 0 || name.Contains(':') || !names.Add(name))
                        throw new ArgumentException("Use a distinct short name for each API.");
                    overrides[$"Apis:{name}:Url"] = api[^1];
                    break;
                case "demo":
                case "allow-control":
                case "allowcontrol":
                    overrides[key.Replace("-", "")] = option.Length == 2 || i + 1 < args.Length && bool.TryParse(args[i + 1], out _)
                        ? ReadValue() : "true";
                    break;
                case "language": overrides["Branding:Language"] = ReadValue(); break;
                case "path": overrides["DashboardPath"] = ReadValue(); break;
                case "urls" when legacy:
                    // The example test host supplies this option. Only the validated loopback port below controls Kestrel.
                    ReadValue();
                    break;
                default:
                    if (key.EndsWith("Token", StringComparison.OrdinalIgnoreCase))
                        throw new ArgumentException("Store the token in an environment variable or use a token file.");
                    if (key.ToLowerInvariant() is not ("port" or "dashboardpath" or "title" or "tokenfile") &&
                        !new[] { "apis:", "branding:", "logs:", "alerts:" }.Any(prefix => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                        throw new ArgumentException("Unknown viewer option. See --help.");
                    overrides[key] = ReadValue();
                    break;
            }
        }

        var source = new ConfigurationBuilder();
        if (configPath is not null) source.AddJsonFile(configPath, optional: false, reloadOnChange: false);
        if (legacy) source.AddEnvironmentVariables();
        source.AddEnvironmentVariables("QS_").AddInMemoryCollection(overrides);
        return source.Build();
    }

    internal static string? ReadToken(IConfiguration config, string alias)
    {
        var value = config[$"Apis:{alias}:Token"];
        var file = config[$"Apis:{alias}:TokenFile"];
        if (alias.Equals("api", StringComparison.OrdinalIgnoreCase) && value is null && file is null)
        {
            value = config["Token"];
            file = config["TokenFile"];
        }
        if (!string.IsNullOrEmpty(file))
        {
            if (!string.IsNullOrEmpty(value)) throw new ArgumentException($"Choose one token source for {alias}.");
            using var stream = File.OpenRead(file);
            if (stream.Length is 0 or > 32768) throw new ArgumentException("Token file is empty or too large.");
            using var reader = new StreamReader(stream);
            value = reader.ReadToEnd().Trim();
            if (value.Length == 0) throw new ArgumentException("Empty token file.");
        }
        if (value?.Any(char.IsControl) is true) throw new ArgumentException("Unexpected control character in token.");
        return value;
    }
}
