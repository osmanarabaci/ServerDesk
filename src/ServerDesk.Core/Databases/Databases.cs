using System.Text.Json;
using ServerDesk.Core.Inventory;

namespace ServerDesk.Core.Databases;

public enum DbEngine
{
    SqlServer,
    PostgreSql,
    MySql,
}

/// <summary>A table or view in the schema tree.</summary>
public sealed record DbObject(string Schema, string Name, bool IsView)
{
    public string DisplayName => Schema.Length > 0 ? $"{Schema}.{Name}" : Name;
}

/// <summary>
/// What a query returned: the first result set that has columns (at most the row limit), the rows
/// affected by statements without results, and how long it took. Cells are display text; NULL is null.
/// </summary>
public sealed record QueryResult(
    IReadOnlyList<string> Columns,
    IReadOnlyList<string?[]> Rows,
    bool Truncated,
    int RecordsAffected,
    TimeSpan Elapsed,
    bool RolledBack);

public static class DbSql
{
    /// <summary>Rows fetched at most per query; the grid says when there were more.</summary>
    public const int RowLimit = 1000;

    public static DbEngine? EngineOf(EndpointProtocol protocol) => protocol switch
    {
        EndpointProtocol.Mssql => DbEngine.SqlServer,
        EndpointProtocol.PostgreSql => DbEngine.PostgreSql,
        EndpointProtocol.MySql => DbEngine.MySql,
        _ => null,
    };

    public static string EngineName(DbEngine engine) => engine switch
    {
        DbEngine.SqlServer => "SQL Server",
        DbEngine.PostgreSql => "PostgreSQL",
        _ => "MySQL",
    };

    /// <summary>The database from the endpoint options (<c>{"database":"app"}</c>), or null for the server default.</summary>
    public static string? DatabaseName(ServerEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (string.IsNullOrWhiteSpace(endpoint.Options)) return null;
        try
        {
            using var json = JsonDocument.Parse(endpoint.Options);
            return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("database", out var db)
                && db.ValueKind == JsonValueKind.String && db.GetString() is { Length: > 0 } name
                ? name
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Quotes an identifier for the engine, doubling the closing quote character.</summary>
    public static string Quote(DbEngine engine, string identifier)
    {
        ArgumentNullException.ThrowIfNull(identifier);
        return engine switch
        {
            DbEngine.SqlServer => "[" + identifier.Replace("]", "]]", StringComparison.Ordinal) + "]",
            DbEngine.MySql => "`" + identifier.Replace("`", "``", StringComparison.Ordinal) + "`",
            _ => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"",
        };
    }

    /// <summary>The first rows of a table or view, as a starting query for the editor.</summary>
    public static string SelectTop(DbEngine engine, DbObject table, int rows = 100)
    {
        ArgumentNullException.ThrowIfNull(table);
        var name = table.Schema.Length > 0 ? $"{Quote(engine, table.Schema)}.{Quote(engine, table.Name)}" : Quote(engine, table.Name);
        return engine == DbEngine.SqlServer ? $"SELECT TOP ({rows}) * FROM {name};" : $"SELECT * FROM {name} LIMIT {rows};";
    }
}
