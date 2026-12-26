using System.Net;
using System.Net.Http.Headers;
using QuartzSupervisor.Dashboard;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;
if (args.Contains("--help") || (string.IsNullOrWhiteSpace(config["Api"]) && !config.GetSection("Apis").Exists()))
{
    Console.WriteLine("""
        Quartz Supervisor · local viewer

        dotnet QuartzSupervisor.Standalone.dll --Api https://example.test/quartz-api
        dotnet QuartzSupervisor.Standalone.dll --Apis:orders:Url https://example.test/quartz-api --Apis:eu:Url https://eu.example.test/quartz-api

        For credentials use the Token or Apis__orders__Token environment variable.
        Open http://127.0.0.1:5210/ or set --Port. Read-only unless --AllowControl true.
        Use --Title, --DashboardPath, --Logs:MinimumLevel Warning or --Logs:Enabled false.
        """);
    return;
}

var port = config.GetValue("Port", 5210);
if (port is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(port), "Use 0 for an automatic port or a number up to 65535.");
builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, port));
builder.WebHost.UseStaticWebAssets();
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);

var dashboardPath = config["DashboardPath"] ?? "/quartz-supervisor";
builder.Services.AddAuthorization(options => options.AddPolicy("EmbeddedOnly", policy => policy.RequireAssertion(_ => false)));
builder.Services.AddQuartzSupervisorDashboard(options =>
{
    options.Path = dashboardPath;
    options.Title = config["Title"] ?? options.Title;
    config.GetSection("Logs").Bind(options.Logs, binder => binder.ErrorOnUnknownConfiguration = true);
    options.RequireAuthentication = false;
    options.ReadOnly = !config.GetValue<bool>("AllowControl");
    options.AdministerPolicy = "EmbeddedOnly";
    options.AddApis(config.GetSection("Apis"));
    if (config["Api"] is { Length: > 0 } address) options.AddApi("api", address);

    foreach (var api in options.Management.Apis)
    {
        if (api.BaseAddress is not { } url)
            throw new InvalidOperationException($"Set Apis:{api.Name}:Url to the Quartz API base address.");
        var token = api.Name == "api" && config["Api"] is not null ? config["Token"] : config[$"Apis:{api.Name}:Token"];
        if (string.IsNullOrWhiteSpace(token)) continue;
        if (url.Scheme != Uri.UriSchemeHttps && !url.IsLoopback)
            throw new InvalidOperationException($"Use HTTPS for the bearer token of {api.Name}.");
        builder.Services.AddHttpClient(api.ClientName, http => http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token));
    }
});

var app = builder.Build();
// This tool is for the local operator. Shared deployments use the authenticated dashboard extension.
app.Use(async (context, next) =>
{
    var request = context.Request;
    var host = request.Host;
    if (context.Connection.RemoteIpAddress is not { } peer || !IPAddress.IsLoopback(peer)
        || host.Port != context.Connection.LocalPort || host.Host is not ("127.0.0.1" or "localhost")
        || request.Headers.Origin is { Count: > 0 } origin && origin != $"http://{host}")
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    context.Response.Headers.ContentSecurityPolicy = "frame-ancestors 'none'";
    await next();
});
app.UseQuartzSupervisorDashboard();
app.MapGet("/", () => Results.LocalRedirect(dashboardPath.TrimEnd('/') + "/"));
app.Run();
