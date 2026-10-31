using Dapper;
using ServerDesk.Core.Inventory;

namespace ServerDesk.Infrastructure.Inventory;

/// <summary>Context environments on SQLite (schema: Migrations/006_kube_contexts.sql).</summary>
public sealed class SqliteKubeContextRepository : IKubeContextRepository
{
    private readonly SqliteDatabase _database;

    public SqliteKubeContextRepository(SqliteDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    public async Task<IReadOnlyDictionary<string, ServerEnvironment>> LoadAsync(CancellationToken cancellationToken = default)
    {
        var connection = await _database.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var rows = await connection.QueryAsync<(string Name, long Environment)>(
                new CommandDefinition("SELECT name, environment FROM kube_contexts;", cancellationToken: cancellationToken)).ConfigureAwait(false);
            return rows.ToDictionary(r => r.Name, r => (ServerEnvironment)r.Environment, StringComparer.Ordinal);
        }
    }

    public async Task SaveAsync(string context, ServerEnvironment environment, CancellationToken cancellationToken = default)
    {
        var connection = await _database.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
            await connection.ExecuteAsync(new CommandDefinition(
                "INSERT INTO kube_contexts (name, environment) VALUES (@Name, @Environment) ON CONFLICT (name) DO UPDATE SET environment = excluded.environment;",
                new { Name = context, Environment = (int)environment }, cancellationToken: cancellationToken)).ConfigureAwait(false);
    }
}
