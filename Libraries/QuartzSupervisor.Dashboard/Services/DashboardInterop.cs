using Microsoft.JSInterop;

namespace QuartzSupervisor.Dashboard.Services;

internal static class DashboardInterop
{
    // A disconnected or expired circuit must never turn a missing confirmation into a write.
    internal static async Task<bool> ConfirmAsync(this IJSRuntime js, string title, string detail, string action, bool destructive = false)
    {
        try { return await js.InvokeAsync<bool>("quartzSupervisorConfirm", title, detail, action, destructive); }
        catch (JSDisconnectedException) { return false; }
        catch (JSException) { return false; }
        catch (OperationCanceledException) { return false; }
    }
}
