using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using QuartzSupervisor.Persistence;

namespace QuartzSupervisor.PostgreSql;

public static class PostgreSqlExtensions
{
    public static IServiceCollection AddQuartzSupervisorPostgreSql(this IServiceCollection services, string connectionString, bool createSchema = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        return services.AddQuartzSupervisorArchive(() => new NpgsqlConnection(connectionString), ArchiveDialect.PostgreSql, createSchema);
    }
}
