namespace QuartzSupervisor.Dashboard.Services;

internal static class DashboardErrors
{
    // Remote bodies, database errors and host exception messages can contain credentials or job data.
    internal static string Describe(Exception error) => error switch
    {
        UnauthorizedAccessException => "Access denied. Check your account and permissions.",
        KeyNotFoundException => "This scheduler or item is no longer available. Refresh and try again.",
        TimeoutException or OperationCanceledException => "The request timed out. Check the current state before retrying.",
        HttpRequestException => "The API could not complete the request. Check the connection and permissions.",
        TimeZoneNotFoundException or InvalidTimeZoneException => "Choose a time zone available on the scheduler.",
        Quartz.ObjectAlreadyExistsException => "An item with that name already exists in this group.",
        ArgumentException or InvalidOperationException when error.Source is "QuartzSupervisor.Integration" or "QuartzSupervisor"
            => error.Message,
        NotSupportedException => "The connected scheduler does not support this operation.",
        _ => "The operation could not be completed. Check the host logs."
    };
}
