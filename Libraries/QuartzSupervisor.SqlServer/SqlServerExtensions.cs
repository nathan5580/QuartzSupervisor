using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using QuartzSupervisor.Persistence;

namespace QuartzSupervisor.SqlServer;

public static class SqlServerExtensions
{
    public static IServiceCollection AddQuartzSupervisorSqlServer(this IServiceCollection services, string connectionString, bool createSchema = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        return services.AddQuartzSupervisorArchive(() => new SqlConnection(connectionString), ArchiveDialect.SqlServer, createSchema);
    }
}
