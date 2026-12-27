# Connect your existing sign-in

Quartz Supervisor runs in an ASP.NET Core host. Keep sign-in, session lifetime and identity management there. Use the dashboard extension for access to pages, individual schedulers, actions and history. Remote Quartz services have separate server-side credentials.

## Already signed in

If this application already uses Identity, cookies, Microsoft Entra ID or another browser sign-in scheme, keep the current authentication registration. Match the names of the roles issued by your identity provider. With no grants the dashboard stays read-only.

```csharp
using QuartzSupervisor.Dashboard;

builder.Services.AddQuartzSupervisor(o => o
    .UseRoles("QuartzViewer", "QuartzOperator", "QuartzAdmin", "QuartzAuditor")
    .AllowAdministration());

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.UseQuartzSupervisor();
app.Run();
```

| With this example | View schedules | Run or pause | Change definitions | Logs | Audit |
| --- | --- | --- | --- | --- | --- |
| QuartzViewer | Yes | | | | |
| QuartzOperator | Yes | Yes | | Yes | |
| QuartzAdmin | Yes | Yes | Yes | Yes | Yes |
| QuartzAuditor | Yes | | | Yes | Yes |

Remove `AllowAdministration()` for a read-only installation. Use `AllowOperations()` to allow operations without definition changes. Roles, resource policies and read-only flags are cumulative. Enabling administration does not give a read-only API write access. Without a role preset or named policy, any authenticated account can access enabled features, so set the intended policies before enabling controls.

## Choose a browser scheme

- **ASP.NET Core Identity** should use its existing application cookie. Leave `AuthenticationSchemes` empty to use the host default. For several schemes, specify the registered browser scheme, for example `[IdentityConstants.ApplicationScheme]` for Identity. Make sure a challenge reaches the host login flow.
- **An existing signed cookie** can use `o.AuthenticationSchemes = ["Cookies"]` when that is the registered name. Cover the dashboard path and its SignalR connection with the cookie scope. Use HTTPS, validate the principal, share protected data protection keys between replicas and use antiforgery protection. See [cookie authentication](https://learn.microsoft.com/aspnet/core/security/authentication/cookie).
- **OpenID Connect and Microsoft Entra ID** normally sign the browser into a local cookie. Keep the provider challenge and the cookie authentication defaults. Register the redirect URI at the identity provider, use code flow with PKCE and validate the intended tenant, issuer and audiences. Map role claims from the validated identity. For Entra ID, the host can use Microsoft.Identity.Web. See [OpenID Connect for server-rendered applications](https://learn.microsoft.com/aspnet/core/security/authentication/configure-oidc-web-authentication).
- **Windows authentication** can use the host's IIS or Negotiate identity. Grant access by policies for the relevant domain groups. With Kerberos or NTLM, check that the proxy supports the connection behavior required by [ASP.NET Core Windows authentication](https://learn.microsoft.com/aspnet/core/security/authentication/windowsauth).
- **An access gateway** must authenticate the request on the server. Validate the gateway's signed assertion using a trusted issuer, audience and lifetime in an ASP.NET Core authentication handler. Restrict direct access to the origin and strip spoofable client identity headers at the boundary. A forwarded display name or a role supplied by the browser is insufficient.
- **A custom scheme** should return a validated `ClaimsPrincipal` with a stable subject, issuer and role claims. Register the scheme with the host's authentication middleware and keep the interactive session valid during the SignalR handshake. The sample header handler is a development test fixture.

## Limit a team to its scheduler

In this example, a user needs the host role to open the dashboard and a separate claim to see a scheduler. The authorizing resource is the exact local name or the API-qualified name. A matching claim for `orders/Billing` does not give access to `stock/Billing`.

```csharp
builder.Services.AddAuthorization(policies =>
{
    policies.AddPolicy("Team", p => p.RequireAuthenticatedUser().RequireRole("Ops"));
    policies.AddPolicy("AllowedScheduler", p => p.RequireAssertion(ctx =>
        ctx.Resource is string name && ctx.User.HasClaim("quartz-scheduler", name)));
    policies.AddPolicy("Run", p => p.RequireClaim("quartz-command", "run"));
    policies.AddPolicy("ReadLog", p => p.RequireClaim("quartz-log", "read"));
    policies.AddPolicy("Audit", p => p.RequireClaim("quartz-audit", "read"));
});

builder.Services.AddQuartzSupervisor(o =>
{
    o.UseAuthorization("Team").AllowOperations("Run");
    o.ViewPolicy = "AllowedScheduler";
    o.LogsPolicy = "ReadLog";
    o.AuditPolicy = "Audit";
    o.AddApi("orders", "https://orders.example/quartz-api", "Billing");
});
```

Use a scheduler policy for resource-specific checks. The outer access policy must also work for HTTP and SignalR endpoints. Pass remote credentials through the [server-side client](configuration.md#connect-a-service-identity). Limit each service identity to its necessary permissions.

## Verify the deployment

1. Open a private window. The dashboard and its SignalR endpoint must require sign-in.
2. Use a viewer account. Confirm that scheduler names, pages and records are restricted and writes are unavailable.
3. Exercise an operator command against an isolated scheduler and review the audit trail from a separate authorized account.
4. Sign out or expire the session and verify that the host disconnects or revalidates existing circuits. Known expired tickets and tokens are rejected by dashboard operations. The host owns session revocation and periodic revalidation.
5. Behind a reverse proxy, forward WebSocket upgrades and keep the public prefix for static assets, the sign-in callback and the circuit. Forward scheme and host information only from trusted proxies.

The [authorization tests](../Tests/QuartzSupervisor.Tests) and [browser suite](../Tests/Browser/dashboard.test.mjs) exercise local policies, signed test sessions, separate roles and a prefixed application. Verify external identity provider settings against your own tenant.
