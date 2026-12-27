using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.JSInterop;
using QuartzSupervisor.Integration;

namespace QuartzSupervisor.Dashboard.Services;

/// <summary>Browser favorites are navigation shortcuts, never a source of authority.</summary>
internal sealed class DashboardBookmarks(DashboardContext context, AuthenticationStateProvider identity, IJSRuntime js) : IDisposable
{
    private const int Limit = 30;
    private readonly List<DashboardMatch> _entries = [];
    private string? _key;
    private bool _disposed;
    internal event Action? Changed;
    internal IEnumerable<DashboardMatch> Visible => _entries.Where(e => context.Schedulers.Any(s => !s.IsEndpoint && s.Name == e.Scheduler));
    internal bool IsPinned(DashboardMatch job) => _entries.Contains(job);
    internal bool Full => _entries.Count >= Limit;

    internal async Task LoadAsync()
    {
        identity.AuthenticationStateChanged -= Reset;
        identity.AuthenticationStateChanged += Reset;
        var user = (await identity.GetAuthenticationStateAsync()).User;
        var subject = user.FindFirst(ClaimTypes.NameIdentifier) ?? user.FindFirst("sub") ?? user.FindFirst(ClaimTypes.Name);
        // Keep sessions without a stable identity in memory. An anonymous local viewer owns its own browser.
        if (subject is null && user.Identity?.IsAuthenticated == true) return;
        var scope = string.Join('\n', context.RootPath, subject?.Issuer, subject?.Value, user.Identity?.AuthenticationType);
        _key = "QuartzSupervisor.favorites." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope)));
        try
        {
            var items = await js.InvokeAsync<DashboardMatch[]>("quartzSupervisorFavorites.read", _key);
            if (_key is null || _disposed) return;
            _entries.Clear();
            _entries.AddRange(items.Where(item => item is { Kind: "job", Name.Length: > 0 and <= 400, Group.Length: > 0 and <= 400, Scheduler.Length: > 0 and <= 900 })
                .Distinct().Take(Limit));
            Changed?.Invoke();
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or OperationCanceledException) { }
    }

    internal async Task ToggleAsync(DashboardMatch job)
    {
        if (!_entries.Remove(job) && !Full) _entries.Insert(0, job);
        Changed?.Invoke();
        if (_key is null) return;
        try { await js.InvokeVoidAsync("quartzSupervisorFavorites.write", _key, _entries.ToArray()); }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or OperationCanceledException) { }
    }

    private void Reset(Task<AuthenticationState> next)
    {
        _key = null;
        _entries.Clear();
        Changed?.Invoke();
    }

    public void Dispose()
    {
        _disposed = true;
        identity.AuthenticationStateChanged -= Reset;
    }
}
