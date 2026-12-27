using System.Net;
using System.Net.Http.Headers;
using QuartzSupervisor.Dashboard;

if (args.Any(arg => arg is "--help" or "-h" or "-?"))
{
    Console.WriteLine(ViewerArguments.Usage);
    return 0;
}
if (args.Contains("--version"))
{
    Console.WriteLine(ViewerArguments.Version);
    return 0;
}

try
{
    var legacy = typeof(ViewerArguments).Assembly.GetName().Name == "QuartzSupervisor.Standalone";
    var config = ViewerArguments.Parse(args, legacy);
    var demo = config.GetValue<bool>("Demo");
    var container = Environment.GetEnvironmentVariable("QS_CONTAINER") == "true";
    var hasApis = config.GetSection("Apis").GetChildren().Any(a => a["Url"] is not null || a.Value is not null);
    var single = config["Api"];
    if (!demo && !hasApis && string.IsNullOrWhiteSpace(single))
    {
        Console.WriteLine(ViewerArguments.Usage);
        return args.Length == 0 ? 0 : 2;
    }
    if (demo && (hasApis || !string.IsNullOrWhiteSpace(single)))
        throw new ArgumentException("Choose the isolated demo or configure APIs separately.");
    if (container && config.GetValue<bool>("AllowControl"))
        throw new ArgumentException("The container viewer is read-only. Use an authenticated ASP.NET Core host for shared controls.");

    var port = config.GetValue("Port", container ? 8080 : 5210);
    if (port is < 0 or > 65535) throw new ArgumentException("Choose a port between 0 and 65535.");
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions
    {
        Args = [],
        ContentRootPath = AppContext.BaseDirectory,
        WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot")
    });
    builder.WebHost.ConfigureKestrel(server =>
    {
        if (container) server.ListenAnyIP(port);
        else server.Listen(IPAddress.Loopback, port);
    });
    builder.WebHost.UseStaticWebAssets();
    builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
    builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
    builder.Logging.AddFilter("Quartz", LogLevel.Warning);

    var path = config["DashboardPath"] ?? "/quartz-supervisor";
    if (demo) ViewerDemo.Register(builder.Services);
    builder.Services.AddAuthorization(options => options.AddPolicy("EmbeddedOnly", policy => policy.RequireAssertion(_ => false)));
    builder.Services.AddQuartzSupervisor(options =>
    {
        options.Path = path;
        options.Title = config["Title"] ?? options.Title;
        config.GetSection("Branding").Bind(options.Appearance, binder => binder.ErrorOnUnknownConfiguration = true);
        config.GetSection("Logs").Bind(options.Logs, binder => binder.ErrorOnUnknownConfiguration = true);
        config.GetSection("Alerts").Bind(options.Management.Alerts, binder => binder.ErrorOnUnknownConfiguration = true);
        options.RequireAuthentication = false;
        options.ReadOnly = container || !(demo || config.GetValue<bool>("AllowControl"));
        options.AdministerPolicy = "EmbeddedOnly";
        if (demo) return;

        if (single is { Length: > 0 })
        {
            if (config["Apis:api:Url"] is not null) throw new ArgumentException("The default API is already configured.");
            config["Apis:api:Url"] = single;
        }
        options.AddApis(config.GetSection("Apis"));
        foreach (var api in options.Management.Apis)
        {
            if (api.BaseAddress is not { } url)
                throw new ArgumentException($"Set Apis:{api.Name}:Url to the Quartz API base address.");
            var token = ViewerArguments.ReadToken(config, api.Name);
            if (string.IsNullOrWhiteSpace(token)) continue;
            if (url.Scheme != Uri.UriSchemeHttps && !url.IsLoopback)
                throw new ArgumentException($"Use HTTPS for the bearer token of {api.Name}.");
            builder.Services.AddHttpClient(api.ClientName, http => http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token));
        }
    });

    await using var app = builder.Build();
    // Container images must be published to host loopback only. Host checks also apply to WebSocket handshakes.
    app.Use(async (context, next) =>
    {
        var request = context.Request;
        var host = request.Host;
        if (!container && (context.Connection.RemoteIpAddress is not { } peer || !IPAddress.IsLoopback(peer) || host.Port != context.Connection.LocalPort)
            || host.Host is not ("127.0.0.1" or "localhost")
            || request.Headers.Origin is { Count: > 0 } origin && origin != $"http://{host}")
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        context.Response.Headers.ContentSecurityPolicy = "frame-ancestors 'none'";
        await next();
    });
    app.UseQuartzSupervisor();
    app.MapGet("/", () => Results.LocalRedirect(path.TrimEnd('/') + "/"));
    await app.StartAsync();
    if (!container)
    {
        var address = app.Urls.FirstOrDefault(url => url.StartsWith("http://127.0.0.1:", StringComparison.Ordinal));
        Console.WriteLine($"Quartz Supervisor · {address}{path.TrimEnd('/')}/");
    }
    await app.WaitForShutdownAsync();
    return 0;
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine($"Quartz Supervisor · {ex.Message}");
}
catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or FormatException)
{
    // Configuration errors may contain a connection string or an invalid credential.
    Console.Error.WriteLine("Quartz Supervisor · Check viewer settings, file access and port availability. See --help.");
}
return 2;
