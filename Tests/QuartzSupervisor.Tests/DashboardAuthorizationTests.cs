using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Quartz;
using QuartzSupervisor.Dashboard;
using QuartzSupervisor.Dashboard.Services;
using QuartzSupervisor.Integration;
using Xunit;

namespace QuartzSupervisor.Tests;

public sealed class DashboardAuthorizationTests
{
    [Fact]
    public async Task Short_registration_is_read_only_even_for_an_authenticated_administrator()
    {
        var builder = WebApplication.CreateBuilder();
        var user = new MutableAuthenticationState();
        user.SetUser("owner", "administrator");
        builder.Services.AddQuartzSupervisor();
        builder.Services.AddScoped<AuthenticationStateProvider>(_ => user);
        await using var app = builder.Build();
        await using var scope = app.Services.CreateAsyncScope();
        var access = scope.ServiceProvider.GetRequiredService<ISchedulerDashboardAccess>();
        Assert.Equal("owner", await access.AuthorizeAsync("orders", DashboardPermission.View, default));
        foreach (var permission in new[] { DashboardPermission.Operate, DashboardPermission.Administer, DashboardPermission.ViewAudit })
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => access.AuthorizeAsync("orders", permission, default).AsTask());
        app.Services.GetRequiredService<QuartzSupervisorOptions>().AllowOperations();
        Assert.Equal("owner", await access.AuthorizeAsync("orders", DashboardPermission.Operate, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => access.AuthorizeAsync("orders", DashboardPermission.Administer, default).AsTask());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Admin_policy_alone_cannot_grant_operations_to_other_readers(bool useRoles, bool useOperatorPolicy)
    {
        var builder = WebApplication.CreateBuilder();
        var user = new MutableAuthenticationState();
        builder.Services.AddAuthorization(policies =>
        {
            policies.AddPolicy("Manage", p => p.RequireRole("administrator"));
            policies.AddPolicy("Control", p => p.RequireRole("operator", "administrator"));
        });
        builder.Services.AddQuartzSupervisor(options =>
        {
            options.AllowAdministration("Manage");
            if (useRoles) options.UseRoles();
            if (useOperatorPolicy) options.AllowOperations("Control");
        });
        builder.Services.AddScoped<AuthenticationStateProvider>(_ => user);
        await using var app = builder.Build();
        await using var scope = app.Services.CreateAsyncScope();
        var access = scope.ServiceProvider.GetRequiredService<ISchedulerDashboardAccess>();
        Task<string> Check(DashboardPermission permission) => access.AuthorizeAsync("orders", permission, default).AsTask();

        user.SetUser("reader", "viewer");
        Assert.Equal("reader", await Check(DashboardPermission.View));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Check(DashboardPermission.Operate));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Check(DashboardPermission.Administer));

        user.SetUser("runner", "operator");
        if (useRoles || useOperatorPolicy) Assert.Equal("runner", await Check(DashboardPermission.Operate));
        else await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Check(DashboardPermission.Operate));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Check(DashboardPermission.Administer));

        user.SetUser("owner", "administrator");
        Assert.Equal("owner", await Check(DashboardPermission.Operate));
        Assert.Equal("owner", await Check(DashboardPermission.Administer));
    }

    [Theory]
    [InlineData("viewer", true, false, false, false, false)]
    [InlineData("operator", true, true, false, true, false)]
    [InlineData("administrator", true, true, true, true, true)]
    [InlineData("auditor", true, false, false, true, true)]
    [InlineData("unknown", false, false, false, false, false)]
    public async Task Role_matrix_keeps_auditors_independent_of_mutations(string role, bool view, bool operate, bool administer, bool logs, bool audit)
    {
        var builder = WebApplication.CreateBuilder();
        var user = new MutableAuthenticationState();
        user.SetUser("person", role);
        builder.Services.AddQuartzSupervisor(o => o.UseRoles().AllowAdministration());
        builder.Services.AddScoped<AuthenticationStateProvider>(_ => user);
        await using var app = builder.Build();
        await using var scope = app.Services.CreateAsyncScope();
        var access = scope.ServiceProvider.GetRequiredService<ISchedulerDashboardAccess>();
        foreach (var (permission, allowed) in new[]
        {
            (DashboardPermission.View, view), (DashboardPermission.Operate, operate),
            (DashboardPermission.Administer, administer), (DashboardPermission.ViewLogs, logs),
            (DashboardPermission.ViewAudit, audit)
        })
        {
            var call = access.AuthorizeAsync("orders", permission, default).AsTask();
            if (allowed) Assert.Equal("person", await call);
            else await Assert.ThrowsAsync<UnauthorizedAccessException>(() => call);
        }
    }

    [Fact]
    public async Task Configured_scheme_and_policy_cover_the_dashboard_and_its_live_connection_only()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("unrelated")
            .AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>("dashboard", _ => { });
        builder.Services.AddAuthorization(o => o.AddPolicy("Team", p => p.RequireRole("DashboardAdmin")));
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Dashboard:Path"] = "/ops/quartz",
            ["Dashboard:AuthenticationSchemes:0"] = "dashboard",
            ["Dashboard:AccessPolicy"] = "Team",
            ["Dashboard:ReadOnly"] = "true",
            ["Dashboard:Title"] = "Operations board",
            ["Dashboard:Logs:MinimumLevel"] = "Warning"
        });
        builder.Services.AddQuartzSupervisorDashboard(builder.Configuration.GetSection("Dashboard"));
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseAntiforgery();
        app.MapGet("/health", () => "ok");
        app.MapQuartzSupervisorDashboard();
        await app.StartAsync();

        using var client = app.GetTestClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/ops/quartz/logs")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync("/ops/quartz/_blazor/negotiate?negotiateVersion=1", null)).StatusCode);
        client.DefaultRequestHeaders.Add("X-Test-User", "reader");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/ops/quartz/")).StatusCode);
        client.DefaultRequestHeaders.Add("X-Test-Dashboard-Admin", "true");
        Assert.Contains("Operations board", await client.GetStringAsync("/ops/quartz/"));
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/ops/quartz/_blazor/negotiate?negotiateVersion=1", null)).StatusCode);
        var settings = app.Services.GetRequiredService<QuartzSupervisorOptions>();
        Assert.True(settings.ReadOnly);
        Assert.Equal(LogLevel.Warning, settings.Logs.MinimumLevel);
    }

    [Fact]
    public async Task Operational_events_are_scoped_redacted_bounded_and_authorized_independently_of_the_audit()
    {
        var identity = new MutableAuthenticationState();
        identity.SetUser("operator", "diagnostics");
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddQuartz(q => q.ConfigureScheduler(s => s.InstanceName = "billing"));
        builder.Services.AddAuthorization(o => o.AddPolicy("Troubleshoot", p => p.RequireRole("diagnostics")));
        builder.Services.AddQuartzSupervisorDashboard(o =>
        {
            o.AllowAdministration();
            o.LogsPolicy = "Troubleshoot";
            o.Logs.Capacity = 2;
            o.Logs.IncludeTargetNames = false;
            o.Logs.SchedulerEvents = false;
            o.Logs.Connections = false;
            o.Management.AuditCapacity = 1;
        });
        builder.Services.AddScoped<AuthenticationStateProvider>(_ => identity);
        await using var app = builder.Build();
        await using var scope = app.Services.CreateAsyncScope();
        var commands = scope.ServiceProvider.GetRequiredService<ISchedulerDashboardCommands>();
        var queries = scope.ServiceProvider.GetRequiredService<ISchedulerDashboardQueries>();
        var scheduler = await scope.ServiceProvider.GetRequiredService<ISchedulerFactory>().GetScheduler();
        var ct = CancellationToken.None;
        try
        {
            await commands.StartSchedulerAsync("billing", ct);
            await commands.StandbySchedulerAsync("billing", ct);
            await commands.StartSchedulerAsync("billing", ct);
            var events = await queries.GetLogsAsync("billing", ct);
            Assert.Equal(["scheduler.start accepted", "scheduler.standby accepted"], events.Select(e => e.EventName));
            Assert.All(events, e => Assert.Null(e.Target));
            Assert.Empty(await queries.GetLogsAsync("other", ct));
            Assert.Equal("operator", Assert.Single(await queries.GetAuditAsync("billing", ct)).Actor);
            identity.SetUser("reader");
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => queries.GetLogsAsync("billing", ct));
            identity.SetUser("viewer", "diagnostics");
            var options = app.Services.GetRequiredService<QuartzSupervisorOptions>();
            options.ReadOnly = true;
            Assert.NotEmpty(await queries.GetLogsAsync("billing", ct));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => commands.StandbySchedulerAsync("billing", ct));
            options.Logs.Enabled = false;
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => queries.GetLogsAsync("billing", ct));
        }
        finally { await scheduler.Shutdown(); }
    }

    [Fact]
    public void Configuration_rejects_mistyped_log_options_and_ambiguous_authentication()
    {
        var section = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Logs:IncludeSensitiveData"] = "true" }).Build();
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddQuartzSupervisorDashboard(section));
        Assert.Throws<ArgumentException>(() => new ServiceCollection().AddQuartzSupervisorDashboard(o =>
        {
            o.RequireAuthentication = false;
            o.AuthenticationSchemes = ["Cookies"];
        }));
    }

    [Fact]
    public async Task Dashboard_requires_authentication_without_protecting_host_api_routes()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddQuartzSupervisorDashboard();
        builder.Services.AddQuartz(options => options.UseInMemoryStore());
        builder.Services.AddAuthentication("test")
            .AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>("test", _ => { });

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseAntiforgery();
        app.MapGet("/api/health", () => Results.Ok(new { status = "ok" }));
        app.MapQuartzSupervisorDashboard();
        await app.StartAsync();

        using var anonymousClient = app.GetTestClient();
        Assert.Equal(HttpStatusCode.OK, (await anonymousClient.GetAsync("/api/health")).StatusCode);
        foreach (var path in new[] { "/quartz-supervisor", "/quartz-supervisor/jobs", "/quartz-supervisor/triggers", "/quartz-supervisor/timeline" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymousClient.GetAsync(path)).StatusCode);

        using var authenticatedClient = app.GetTestClient();
        authenticatedClient.DefaultRequestHeaders.Add("X-Test-User", "operator");
        var dashboard = await authenticatedClient.GetAsync("/quartz-supervisor");
        Assert.Equal(HttpStatusCode.OK, dashboard.StatusCode);
        Assert.Contains("Quartz Supervisor", await dashboard.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dashboard_accepts_a_host_named_authorization_policy()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddQuartzSupervisorDashboard();
        builder.Services.AddQuartz(options => options.UseInMemoryStore());
        builder.Services.AddAuthorization(options =>
            options.AddPolicy("DashboardAdmin", policy => policy.RequireRole("DashboardAdmin")));
        builder.Services.AddAuthentication("test")
            .AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>("test", _ => { });

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseAntiforgery();
        app.MapGet("/api/health", () => Results.Ok(new { status = "ok" }));
        app.MapQuartzSupervisorDashboard().RequireAuthorization("DashboardAdmin");
        await app.StartAsync();

        using var readerClient = app.GetTestClient();
        readerClient.DefaultRequestHeaders.Add("X-Test-User", "reader");
        Assert.Equal(HttpStatusCode.Forbidden, (await readerClient.GetAsync("/quartz-supervisor")).StatusCode);

        using var adminClient = app.GetTestClient();
        adminClient.DefaultRequestHeaders.Add("X-Test-User", "operator");
        adminClient.DefaultRequestHeaders.Add("X-Test-Dashboard-Admin", "true");
        Assert.Equal(HttpStatusCode.OK, (await adminClient.GetAsync("/quartz-supervisor")).StatusCode);

        using var anonymousClient = app.GetTestClient();
        Assert.Equal(HttpStatusCode.OK, (await anonymousClient.GetAsync("/api/health")).StatusCode);
    }

    [Theory]
    [InlineData("/quartz-supervisor", "")]
    [InlineData("/operations/work", "")]
    [InlineData("/operations/work", "/proxy")]
    public async Task Anonymous_mapping_supports_custom_prefix_pathbase_and_a_host_component_app(string prefix, string pathBase)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddQuartz(options => options.UseInMemoryStore());
        builder.Services.AddQuartzSupervisorDashboard(options =>
        {
            options.Path = prefix;
            options.RequireAuthentication = false;
            options.Title = "Embedded operations";
        });
        await using var app = builder.Build();
        if (pathBase.Length != 0) app.UsePathBase(pathBase);
        app.UseAntiforgery();
        app.MapRazorComponents<HostComponent>().AddInteractiveServerRenderMode();
        app.MapQuartzSupervisorDashboard();
        await app.StartAsync();
        using var client = app.GetTestClient();
        foreach (var page in new[] { "", "/jobs", "/triggers", "/timeline" })
        {
            var response = await client.GetAsync(pathBase + prefix + page);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var html = await response.Content.ReadAsStringAsync();
            Assert.Contains($"<base href=\"{pathBase}{prefix}/\"", html, StringComparison.Ordinal);
            Assert.Contains($"src=\"{pathBase}/_framework/blazor.web.js\"", html, StringComparison.Ordinal);
            Assert.Contains($"src=\"{pathBase}/_content/QuartzSupervisor/dashboard-theme.js\"", html, StringComparison.Ordinal);
        }
        Assert.Contains("Host application", await client.GetStringAsync(pathBase + "/"), StringComparison.Ordinal);
        var negotiate = await client.PostAsync(pathBase + prefix + "/_blazor/negotiate?negotiateVersion=1", new StringContent(""));
        Assert.Equal(HttpStatusCode.OK, negotiate.StatusCode);
        var hostNegotiate = await client.PostAsync(pathBase + "/_blazor/negotiate?negotiateVersion=1", new StringContent(""));
        Assert.Equal(HttpStatusCode.OK, hostNegotiate.StatusCode);
        if (prefix != "/quartz-supervisor")
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(pathBase + "/quartz-supervisor")).StatusCode);
    }

    [Fact]
    public async Task Current_scoped_identity_and_host_mapping_policy_are_rechecked_for_commands()
    {
        var identity = new MutableAuthenticationState();
        identity.SetUser("operator", "DashboardAdmin");
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddQuartz(options => options.UseInMemoryStore());
        builder.Services.AddQuartzSupervisorDashboard(o => o.AllowOperations());
        builder.Services.AddScoped<AuthenticationStateProvider>(_ => identity);
        builder.Services.AddAuthorization(options => options.AddPolicy("DashboardAdmin", policy => policy.RequireRole("DashboardAdmin")));
        await using var app = builder.Build();
        app.UseAntiforgery();
        app.MapQuartzSupervisorDashboard().RequireAuthorization("DashboardAdmin");
        await app.StartAsync();
        await using var scope = app.Services.CreateAsyncScope();
        var scheduler = await scope.ServiceProvider.GetRequiredService<ISchedulerFactory>().GetScheduler();
        var commands = scope.ServiceProvider.GetRequiredService<ISchedulerDashboardCommands>();
        await commands.StartSchedulerAsync(scheduler.SchedulerName, CancellationToken.None);
        identity.SetUser("reader");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => commands.StandbySchedulerAsync(scheduler.SchedulerName, CancellationToken.None));
        Assert.Equal("Running", (await scheduler.GetStatus()).ToString());
        identity.SetUser("operator", "DashboardAdmin");
        await commands.StandbySchedulerAsync(scheduler.SchedulerName, CancellationToken.None);
        Assert.Equal("Standby", (await scheduler.GetStatus()).ToString());
        identity.SetAnonymous();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => commands.StartSchedulerAsync(scheduler.SchedulerName, CancellationToken.None));
        await scheduler.Shutdown();
    }

    [Fact]
    public async Task Named_permissions_use_scheduler_resource_and_read_only_blocks_all_writes()
    {
        var identity = new MutableAuthenticationState();
        identity.SetUser("operator", "operator");
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddQuartz(options => options.UseInMemoryStore());
        builder.Services.AddQuartzSupervisorDashboard(options =>
        {
            options.AllowAdministration();
            options.ViewPolicy = "Tenant";
            options.OperatePolicy = "Operate";
            options.AdministerPolicy = "Administer";
        });
        builder.Services.AddScoped<AuthenticationStateProvider>(_ => identity);
        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy("Tenant", policy => policy.RequireAssertion(context => Equals(context.Resource, "allowed")));
            options.AddPolicy("Operate", policy => policy.RequireRole("operator"));
            options.AddPolicy("Administer", policy => policy.RequireRole("administrator"));
        });
        await using var app = builder.Build();
        await using var scope = app.Services.CreateAsyncScope();
        var access = scope.ServiceProvider.GetRequiredService<ISchedulerDashboardAccess>();
        Assert.Equal("operator", await access.AuthorizeAsync("allowed", DashboardPermission.Operate, CancellationToken.None));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => access.AuthorizeAsync("other", DashboardPermission.View, CancellationToken.None).AsTask());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => access.AuthorizeAsync("allowed", DashboardPermission.Administer, CancellationToken.None).AsTask());
        app.Services.GetRequiredService<QuartzSupervisorOptions>().ReadOnly = true;
        Assert.Equal("operator", await access.AuthorizeAsync("allowed", DashboardPermission.View, CancellationToken.None));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => access.AuthorizeAsync("allowed", DashboardPermission.Operate, CancellationToken.None).AsTask());
    }

    [Fact]
    public async Task Explicit_anonymous_opt_in_permits_commands_without_an_authentication_scheme()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddQuartz(options => options.UseInMemoryStore());
        builder.Services.AddQuartzSupervisorDashboard(options => { options.RequireAuthentication = false; options.AllowOperations(); });
        await using var app = builder.Build();
        await using var scope = app.Services.CreateAsyncScope();
        var scheduler = await scope.ServiceProvider.GetRequiredService<ISchedulerFactory>().GetScheduler();
        var commands = scope.ServiceProvider.GetRequiredService<ISchedulerDashboardCommands>();
        await commands.StartSchedulerAsync(scheduler.SchedulerName, CancellationToken.None);
        Assert.Equal("Running", (await scheduler.GetStatus()).ToString());
        await commands.StandbySchedulerAsync(scheduler.SchedulerName, CancellationToken.None);
        Assert.Equal("Standby", (await scheduler.GetStatus()).ToString());
        await scheduler.Shutdown();
    }

    [Fact]
    public async Task Expired_identity_is_rejected_even_when_the_provider_still_reports_authenticated()
    {
        var identity = new MutableAuthenticationState();
        identity.SetUser("operator");
        identity.Expire();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddQuartz(options => options.UseInMemoryStore());
        builder.Services.AddQuartzSupervisorDashboard();
        builder.Services.AddScoped<AuthenticationStateProvider>(_ => identity);
        await using var app = builder.Build();
        await using var scope = app.Services.CreateAsyncScope();
        var access = scope.ServiceProvider.GetRequiredService<ISchedulerDashboardAccess>();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            access.AuthorizeAsync("scheduler", DashboardPermission.View, CancellationToken.None).AsTask());
    }

    [Theory]
    [InlineData("/")]
    [InlineData("//unsafe")]
    [InlineData("/safe/../unsafe")]
    [InlineData("/unsafe?query")]
    public void Invalid_dashboard_paths_are_rejected_at_registration(string path)
    {
        var services = new ServiceCollection();
        Assert.Throws<ArgumentException>(() =>
            services.AddQuartzSupervisorDashboard(options => options.Path = path));
    }

    [Fact]
    public void Context_encodes_identity_and_preserves_proxy_base()
    {
        var navigation = new TestNavigation("https://host/proxy/ops/", "https://host/proxy/ops/jobs?scheduler=alpha");
        var context = new DashboardContext(navigation, new HttpContextAccessor(), new QuartzSupervisorOptions { Path = "/ops" }, new AllowAccess());
        Assert.Equal("/proxy/ops", context.RootPath);
        Assert.Equal("alpha", context.SchedulerName);
        var url = context.Url("job", query: new Dictionary<string, string?> { ["group"] = "a/b", ["name"] = "x & y" });
        Assert.Contains("group=a%2Fb", url, StringComparison.Ordinal);
        Assert.Contains("name=x%20%26%20y", url, StringComparison.Ordinal);
        Assert.Equal("/proxy/_content/QuartzSupervisor/dashboard.css", context.Asset("dashboard.css"));
    }

    [Route("/")]
    public sealed class HostComponent : ComponentBase
    {
        protected override void BuildRenderTree(RenderTreeBuilder builder) => builder.AddContent(0, "Host application");
    }

    private sealed class TestNavigation : NavigationManager
    {
        public TestNavigation(string baseUri, string uri) => Initialize(baseUri, uri);
    }

    private sealed class AllowAccess : ISchedulerDashboardAccess
    {
        public ValueTask<string> AuthorizeAsync(string schedulerName, DashboardPermission permission, CancellationToken ct) => ValueTask.FromResult("test");
    }

    private sealed class MutableAuthenticationState : AuthenticationStateProvider
    {
        private ClaimsPrincipal user = new(new ClaimsIdentity());
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(user));
        public void SetUser(string name, params string[] roles)
        {
            user = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, name) }
                .Concat(roles.Select(role => new Claim(ClaimTypes.Role, role))), "test"));
            NotifyAuthenticationStateChanged(Task.FromResult(new AuthenticationState(user)));
        }
        public void Expire() => ((ClaimsIdentity)user.Identity!).AddClaim(
            new Claim("exp", DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)));
        public void SetAnonymous()
        {
            user = new ClaimsPrincipal(new ClaimsIdentity());
            NotifyAuthenticationStateChanged(Task.FromResult(new AuthenticationState(user)));
        }
    }

    private sealed class TestAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-User", out var userName))
                return Task.FromResult(AuthenticateResult.NoResult());

            var claims = new List<Claim> { new(ClaimTypes.Name, userName.ToString()) };
            if (Request.Headers.ContainsKey("X-Test-Dashboard-Admin"))
                claims.Add(new Claim(ClaimTypes.Role, "DashboardAdmin"));

            var identity = new ClaimsIdentity(claims, Scheme.Name);
            var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }
}
