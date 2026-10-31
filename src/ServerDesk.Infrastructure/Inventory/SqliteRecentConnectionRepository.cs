using System.Globalization;
using Dapper;
using ServerDesk.Core.Inventory;

namespace ServerDesk.Infrastructure.Inventory;

/// <summary>Recent connections on SQLite (schema: Migrations/007_recent_connections.sql).</summary>
public sealed class SqliteRecentConnectionRepository : IRecentConnectionRepository
{
    private readonly SqliteDatabase _database;

    public SqliteRecentConnectionRepository(SqliteDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    public async Task AddAsync(RecentConnection connection, int keep = 200, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var db = await _database.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (db.ConfigureAwait(false))
        {
            await db.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO recent_connections (server_id, endpoint_id, kind, at) VALUES (@ServerId, @EndpointId, @Kind, @At);
                DELETE FROM recent_connections WHERE id NOT IN (SELECT id FROM recent_connections ORDER BY at DESC, id DESC LIMIT @Keep);
                """,
                new
                {
                    ServerId = connection.ServerId.ToString(),
                    EndpointId = connection.EndpointId?.ToString(),
                    Kind = (int)connection.Kind,
                    At = connection.At.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                    Keep = keep,
                },
                cancellationToken: cancellationToken)).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<RecentConnection>> LoadAsync(int limit, CancellationToken cancellationToken = default)
    {
        var db = await _database.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (db.ConfigureAwait(false))
        {
            var rows = await db.QueryAsync<(string ServerId, string? EndpointId, long Kind, string At)>(new CommandDefinition(
                "SELECT server_id, endpoint_id, kind, at FROM recent_connections ORDER BY at DESC, id DESC LIMIT @Limit;",
                new { Limit = limit }, cancellationToken: cancellationToken)).ConfigureAwait(false);
            return rows.Select(r => new RecentConnection(Guid.Parse(r.ServerId), r.EndpointId is null ? null : Guid.Parse(r.EndpointId),
                (ConnectionKind)r.Kind, DateTimeOffset.Parse(r.At, CultureInfo.InvariantCulture))).ToList();
        }
    }
}
