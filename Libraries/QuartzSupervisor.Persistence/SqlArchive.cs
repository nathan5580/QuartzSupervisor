using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using QuartzSupervisor.Integration;

namespace QuartzSupervisor.Persistence;

public enum ArchiveDialect { Sqlite, PostgreSql, SqlServer }

public static class ArchiveRegistration
{
    /// <summary>Supply a fresh, unopened connection per batch. A shared table must represent a single trust boundary.</summary>
    public static IServiceCollection AddQuartzSupervisorArchive(this IServiceCollection services,
        Func<DbConnection> connection, ArchiveDialect dialect, bool createSchema = true)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (!Enum.IsDefined(dialect)) throw new ArgumentOutOfRangeException(nameof(dialect));
        if (services.Any(s => s.ServiceType == typeof(ISupervisorStore)))
            throw new InvalidOperationException("Register one Quartz Supervisor archive per host.");
        services.AddSingleton<ISupervisorStore>(new SqlArchive(connection, dialect, createSchema));
        return services;
    }
}

/// <summary>Independent of Quartz's scheduler schema and migrations.</summary>
public sealed class SqlArchive(Func<DbConnection> connection, ArchiveDialect dialect, bool createSchema = true) : ISupervisorStore
{
    private const string Table = "qs_supervisor_events";
    private const string Columns = "record_id, source_id, kind, recorded_utc, payload";
    private const string Parameters = "@id, @source, @kind, @time, @payload";
    private static string Id(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    public static string Schema(ArchiveDialect dialect) => dialect switch
    {
        ArchiveDialect.SqlServer => """
            IF OBJECT_ID(N'qs_supervisor_events', N'U') IS NULL
            BEGIN
                CREATE TABLE qs_supervisor_events (
                    record_id char(64) NOT NULL PRIMARY KEY, source_id char(64) NOT NULL,
                    kind int NOT NULL, recorded_utc bigint NOT NULL, payload nvarchar(max) NOT NULL);
                CREATE INDEX qs_supervisor_lookup ON qs_supervisor_events(source_id, kind, recorded_utc DESC);
                CREATE INDEX qs_supervisor_expiry ON qs_supervisor_events(recorded_utc);
            END
            """,
        ArchiveDialect.PostgreSql or ArchiveDialect.Sqlite => """
            CREATE TABLE IF NOT EXISTS qs_supervisor_events (
                record_id varchar(64) NOT NULL PRIMARY KEY, source_id varchar(64) NOT NULL,
                kind integer NOT NULL, recorded_utc bigint NOT NULL, payload text NOT NULL);
            CREATE INDEX IF NOT EXISTS qs_supervisor_lookup ON qs_supervisor_events(source_id, kind, recorded_utc DESC);
            CREATE INDEX IF NOT EXISTS qs_supervisor_expiry ON qs_supervisor_events(recorded_utc);
            """,
        _ => throw new ArgumentOutOfRangeException(nameof(dialect))
    };

    public async Task InitializeAsync(CancellationToken ct)
    {
        if (!createSchema) return;
        await using var db = connection();
        await db.OpenAsync(ct).ConfigureAwait(false);
        await using var command = db.CreateCommand();
        command.CommandText = Schema(dialect);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task AppendAsync(IReadOnlyList<SupervisorRecord> records, CancellationToken ct)
    {
        if (records.Count == 0) return;
        await using var db = connection();
        await db.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = dialect == ArchiveDialect.SqlServer
            ? $"INSERT INTO {Table} ({Columns}) SELECT {Parameters} WHERE NOT EXISTS (SELECT 1 FROM {Table} WITH (UPDLOCK, HOLDLOCK) WHERE record_id=@id)"
            : $"INSERT INTO {Table} ({Columns}) VALUES ({Parameters}) ON CONFLICT(record_id) DO NOTHING";
        var id = Parameter(command, "@id", DbType.AnsiString, "", 64);
        var source = Parameter(command, "@source", DbType.AnsiString, "", 64);
        var kind = Parameter(command, "@kind", DbType.Int32, 0);
        var time = Parameter(command, "@time", DbType.Int64, 0L);
        var payload = Parameter(command, "@payload", DbType.String, "", dialect == ArchiveDialect.SqlServer ? -1 : 0);
        foreach (var record in records)
        {
            ct.ThrowIfCancellationRequested();
            var scheduler = Id(record.Scheduler);
            id.Value = Id($"{scheduler}/{(int)record.Kind}/{record.Id}");
            source.Value = scheduler;
            kind.Value = (int)record.Kind;
            time.Value = record.TimestampUtc.UtcTicks;
            payload.Value = JsonSerializer.Serialize(record);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SupervisorRecord>> ReadAsync(ArchiveQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Take is < 1 or > 10000) throw new ArgumentOutOfRangeException(nameof(query));
        await using var db = connection();
        await db.OpenAsync(ct).ConfigureAwait(false);
        await using var command = db.CreateCommand();
        var top = dialect == ArchiveDialect.SqlServer ? "TOP (@take) " : "";
        var limit = dialect == ArchiveDialect.SqlServer ? "" : " LIMIT @take";
        command.CommandText = $"SELECT {top}payload FROM {Table} WHERE source_id=@source AND kind=@kind AND recorded_utc>=@start AND recorded_utc<=@end ORDER BY recorded_utc DESC, record_id{limit}";
        Parameter(command, "@source", DbType.AnsiString, Id(query.Scheduler), 64);
        Parameter(command, "@kind", DbType.Int32, (int)query.Kind);
        Parameter(command, "@start", DbType.Int64, query.FromUtc.UtcTicks);
        Parameter(command, "@end", DbType.Int64, query.ToUtc.UtcTicks);
        Parameter(command, "@take", DbType.Int32, query.Take);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var result = new List<SupervisorRecord>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (JsonSerializer.Deserialize<SupervisorRecord>(reader.GetString(0)) is { } entry
                && entry.Scheduler == query.Scheduler && entry.Kind == query.Kind) result.Add(entry);
        }
        return result;
    }

    public async Task PruneAsync(DateTimeOffset olderThanUtc, CancellationToken ct)
    {
        await using var db = connection();
        await db.OpenAsync(ct).ConfigureAwait(false);
        await using var command = db.CreateCommand();
        command.CommandText = $"DELETE FROM {Table} WHERE recorded_utc < @cutoff";
        Parameter(command, "@cutoff", DbType.Int64, olderThanUtc.UtcTicks);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static DbParameter Parameter(DbCommand command, string name, DbType type, object value, int size = 0)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = type;
        if (size != 0) parameter.Size = size;
        parameter.Value = value;
        command.Parameters.Add(parameter);
        return parameter;
    }
}
