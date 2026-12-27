using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using QuartzSupervisor.Integration;

namespace QuartzSupervisor.Dashboard.Hosting;

internal sealed class DashboardMapping
{
    public Func<IEnumerable<Endpoint>>? Endpoints { get; set; }
}

internal sealed class DashboardEndpointMetadata { }

internal sealed class DashboardCircuitIdentity(IHttpContextAccessor http) : CircuitHandler
{
    public bool IsCircuit { get; private set; }
    public DateTimeOffset? ExpiresUtc { get; private set; }

    public override Task OnCircuitOpenedAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        IsCircuit = true;
        CaptureExpiration();
        return Task.CompletedTask;
    }

    public override Task OnConnectionUpAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        CaptureExpiration();
        return Task.CompletedTask;
    }

    private void CaptureExpiration()
    {
        var expires = http.HttpContext?.Features.Get<IAuthenticateResultFeature>()?.AuthenticateResult?.Properties?.ExpiresUtc;
        if (expires is not null) ExpiresUtc = expires;
    }
}

internal sealed class DashboardAccess(
    QuartzSupervisorOptions options,
    AuthenticationStateProvider authentication,
    IAuthorizationService authorization,
    IAuthorizationPolicyProvider policies,
    IHttpContextAccessor http,
    DashboardCircuitIdentity circuit,
    DashboardMapping mapping, ISchedulerTargetPolicy targets) : ISchedulerDashboardAccess
{
    public ValueTask<string> AuthorizeAuditAsync(string schedulerName, CancellationToken ct)
        => AuthorizeAsync(schedulerName, DashboardPermission.ViewAudit, ct);

    public async ValueTask<string> AuthorizeAsync(string schedulerName, DashboardPermission permission, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var changed = false;
        void IdentityChanged(Task<AuthenticationState> _) => Volatile.Write(ref changed, true);
        authentication.AuthenticationStateChanged += IdentityChanged;
        try
        {
            var actor = await CheckAsync(schedulerName, permission, ct);
            if (Volatile.Read(ref changed)) throw new UnauthorizedAccessException("Your session changed. Retry with your current account.");
            return actor;
        }
        finally { authentication.AuthenticationStateChanged -= IdentityChanged; }
    }

    private async ValueTask<string> CheckAsync(string schedulerName, DashboardPermission permission, CancellationToken ct)
    {
        ClaimsPrincipal user;
        if (circuit.IsCircuit)
            user = (await authentication.GetAuthenticationStateAsync()).User;
        else if (http.HttpContext is { } context)
            user = context.User;
        else
        {
            // Programmatic scopes have no browser identity; anonymous access must be explicitly enabled.
            try { user = (await authentication.GetAuthenticationStateAsync()).User; }
            catch (InvalidOperationException) { user = new ClaimsPrincipal(new ClaimsIdentity()); }
        }

        var mutation = permission is DashboardPermission.Operate or DashboardPermission.Administer;
        if (mutation && options.ReadOnly)
            throw new UnauthorizedAccessException("This dashboard is read-only.");
        if (permission == DashboardPermission.Administer && !options.AdministrationEnabled)
            throw new UnauthorizedAccessException("Administration has not been enabled.");
        var expiry = circuit.ExpiresUtc ?? http.HttpContext?.Features.Get<IAuthenticateResultFeature>()?.AuthenticateResult?.Properties?.ExpiresUtc;
        var tokenExpired = long.TryParse(user.FindFirst("exp")?.Value, out var expirySeconds)
            && expirySeconds <= DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (tokenExpired || expiry <= DateTimeOffset.UtcNow || (options.RequireAuthentication && user.Identity?.IsAuthenticated != true))
            throw new UnauthorizedAccessException("Sign in again to use this dashboard.");

        // Read built endpoint metadata, not an early snapshot: includes host RequireAuthorization
        // conventions, inline policies and parent route-group policies after endpoint construction.
        var endpoint = mapping.Endpoints?.Invoke().FirstOrDefault(endpoint =>
            endpoint.Metadata.GetMetadata<DashboardEndpointMetadata>() is not null
            && endpoint is RouteEndpoint route && route.RoutePattern.RawText?.EndsWith("/_blazor", StringComparison.Ordinal) == true);
        if (endpoint is not null)
        {
            var policy = await AuthorizationPolicy.CombineAsync(policies,
                endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>(), endpoint.Metadata.GetOrderedMetadata<AuthorizationPolicy>());
            if (policy is not null && !(await authorization.AuthorizeAsync(user, schedulerName, policy)).Succeeded)
                throw new UnauthorizedAccessException("The host dashboard access policy denied this operation.");
        }

        if (endpoint is null) await RequirePolicyAsync(options.AccessPolicy);
        await RequirePolicyAsync(options.ViewPolicy);
        if (options.Roles is { } roles)
        {
            var allowed = permission switch
            {
                DashboardPermission.Operate => user.IsInRole(roles.Operator) || user.IsInRole(roles.Administrator),
                DashboardPermission.Administer => user.IsInRole(roles.Administrator),
                DashboardPermission.ViewAudit => user.IsInRole(roles.Administrator) || user.IsInRole(roles.Auditor),
                DashboardPermission.ViewLogs => user.IsInRole(roles.Administrator) || user.IsInRole(roles.Auditor) || user.IsInRole(roles.Operator),
                _ => roles.All.Any(user.IsInRole)
            };
            if (!allowed) throw new UnauthorizedAccessException("Your role does not allow this action.");
        }
        if (permission == DashboardPermission.ViewAudit)
        {
            if (options.AuditPolicy is { } audit) await RequirePolicyAsync(audit);
            else if (options.Roles is null)
            {
                // In the absence of an independent audit grant, retain the administrator boundary.
                if (options.ReadOnly || !options.AdministrationEnabled ||
                    !await targets.SupportsAsync(schedulerName, DashboardPermission.Administer, ct))
                    throw new UnauthorizedAccessException("An audit policy or administration grant is required.");
                await RequirePolicyAsync(options.OperatePolicy);
                await RequirePolicyAsync(options.AdministerPolicy);
            }
        }
        if (permission == DashboardPermission.ViewLogs)
        {
            if (!options.Logs.Enabled) throw new UnauthorizedAccessException("The dashboard journal is disabled.");
            await RequirePolicyAsync(options.LogsPolicy);
        }
        if (mutation)
        {
            await RequirePolicyAsync(options.OperatePolicy);
            // An administration-only policy must not implicitly grant everyone operational access.
            // A named operator policy or the role preset supplies a separate operator boundary.
            if (permission == DashboardPermission.Administer ||
                options.AdministrationEnabled && options.OperatePolicy is null && options.Roles is null)
                await RequirePolicyAsync(options.AdministerPolicy);
        }
        if (!await targets.SupportsAsync(schedulerName, permission, ct))
            throw new UnauthorizedAccessException("This API does not allow that operation.");
        return user.Identity?.Name ?? user.FindFirstValue(ClaimTypes.NameIdentifier) ?? "anonymous";

        async Task RequirePolicyAsync(string? policy)
        {
            ct.ThrowIfCancellationRequested();
            if (policy is not null && !(await authorization.AuthorizeAsync(user, schedulerName, policy)).Succeeded)
                throw new UnauthorizedAccessException($"Permission {permission} was denied for scheduler '{schedulerName}'.");
        }
    }
}
