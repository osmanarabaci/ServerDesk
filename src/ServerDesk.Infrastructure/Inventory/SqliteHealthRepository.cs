using System.Globalization;
using Dapper;
using ServerDesk.Core.Health;

namespace ServerDesk.Infrastructure.Inventory;

/// <summary>Health samples on SQLite (schema: Migrations/004_health.sql).</summary>
public sealed class SqliteHealthRepository : IHealthRepository
{
    private readonly SqliteDatabase _database;

    static SqliteHealthRepository() => DefaultTypeMap.MatchNamesWithUnderscores = true;

    public SqliteHealthRepository(SqliteDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    public async Task AddAsync(IReadOnlyList<HealthSample> samples, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (samples.Count == 0) return;
        const string sql = """
            INSERT INTO health_samples (server_id, at, status, cpu, memory, disk, disk_mount, load1, uptime_seconds, note)
            SELECT @ServerId, @At, @Status, @Cpu, @Memory, @Disk, @DiskMount, @Load1, @UptimeSeconds, @Note
            WHERE EXISTS (SELECT 1 FROM servers WHERE id = @ServerId);
            """;
        var connection = await _database.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                // A server deleted during a scan is skipped instead of failing the whole batch.
                await connection.ExecuteAsync(new CommandDefinition(sql, samples.Select(s => new
                {
                    ServerId = s.ServerId.ToString("D", CultureInfo.InvariantCulture),
                    At = Text(s.At),
                    Status = (int)s.Status,
                    s.Cpu,
                    s.Memory,
                    s.Disk,
                    s.DiskMount,
                    s.Load1,
                    UptimeSeconds = s.Uptime is { } up ? (long?)up.TotalSeconds : null,
                    s.Note,
                }), transaction, cancellationToken: cancellationToken)).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async Task<IReadOnlyList<HealthSample>> LoadSinceAsync(DateTimeOffset since, CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT server_id, at, status, cpu, memory, disk, disk_mount, load1, uptime_seconds, note
            FROM health_samples WHERE at >= @Since ORDER BY at;
            """;
        var connection = await _database.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var rows = await connection.QueryAsync<Row>(new CommandDefinition(sql, new { Since = Text(since) }, cancellationToken: cancellationToken))
                .ConfigureAwait(false);
            return rows.Select(r => r.ToModel()).ToList();
        }
    }

    public async Task PruneAsync(DateTimeOffset before, CancellationToken cancellationToken = default)
    {
        var connection = await _database.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
            await connection.ExecuteAsync(new CommandDefinition("DELETE FROM health_samples WHERE at < @Before;", new { Before = Text(before) },
                cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    /// <summary>UTC with a fixed width, so comparing the text compares the time.</summary>
    private static string Text(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

    private sealed class Row
    {
        public string ServerId { get; set; } = "";
        public string At { get; set; } = "";
        public long Status { get; set; }
        public double? Cpu { get; set; }
        public double? Memory { get; set; }
        public double? Disk { get; set; }
        public string? DiskMount { get; set; }
        public double? Load1 { get; set; }
        public long? UptimeSeconds { get; set; }
        public string? Note { get; set; }

        public HealthSample ToModel() => new(
            Guid.Parse(ServerId, CultureInfo.InvariantCulture),
            DateTimeOffset.Parse(At, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal),
            (HealthStatus)Status, Cpu, Memory, Disk, DiskMount, Load1, UptimeSeconds is { } up ? TimeSpan.FromSeconds(up) : null, Note);
    }
}
