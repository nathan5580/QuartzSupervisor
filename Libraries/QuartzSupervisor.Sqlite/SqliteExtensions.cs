using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using QuartzSupervisor.Persistence;

namespace QuartzSupervisor.Sqlite;

public static class SqliteExtensions
{
    public static IServiceCollection AddQuartzSupervisorSqlite(this IServiceCollection services, string connectionString, bool createSchema = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        return services.AddQuartzSupervisorArchive(() => new SqliteConnection(connectionString), ArchiveDialect.Sqlite, createSchema);
    }
}
