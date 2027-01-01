using System.Net;
using System.Text.Json;

namespace QuartzSupervisor.Integration;

// Never expose remote bodies or suggest resending a write whose response was lost.
internal static class CommandOutcome
{
    internal const string Refused = "Access denied. Check your account and permissions.";
    internal const string NotSent = "Not sent because access changed.";
    internal const string Unknown = "Outcome not confirmed. Check the current state before sending another command.";
    internal const string Failed = "Command rejected. Check the host logs.";

    internal const string Unconfirmed = "Unconfirmed";
    internal static string AuditStatus(DashboardAuditEntry entry) => entry.Succeeded ? "accepted"
        : entry.Error == Unconfirmed ? "unconfirmed" : "rejected";

    internal static string Explain(Exception error)
    {
        for (Exception? cause = error; cause is not null; cause = cause.InnerException)
        {
            if (cause is UnauthorizedAccessException or HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized })
                return Refused;
            if (cause is HttpRequestException { StatusCode: HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.Conflict })
                return Failed;
            if (cause is HttpRequestException or OperationCanceledException or TimeoutException or IOException or JsonException)
                return Unknown;
        }
        return Failed;
    }
}
