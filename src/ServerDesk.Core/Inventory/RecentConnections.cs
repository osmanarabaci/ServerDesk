namespace ServerDesk.Core.Inventory;

/// <summary>What was opened; the stored value is part of the schema (Migrations/007_recent_connections.sql).</summary>
public enum ConnectionKind
{
    Ssh = 0,
    Rdp = 1,
    Sftp = 2,
    Database = 3,
    Docker = 4,
}

/// <summary>One opened connection: ids and time only.</summary>
public sealed record RecentConnection(Guid ServerId, Guid? EndpointId, ConnectionKind Kind, DateTimeOffset At);

public interface IRecentConnectionRepository
{
    /// <summary>Records the connection and keeps the newest <paramref name="keep"/> rows.</summary>
    Task AddAsync(RecentConnection connection, int keep = 200, CancellationToken cancellationToken = default);

    /// <summary>Newest first.</summary>
    Task<IReadOnlyList<RecentConnection>> LoadAsync(int limit, CancellationToken cancellationToken = default);
}

public static class RecentConnections
{
    /// <summary>
    /// The newest opening of each (server, kind, endpoint), newest first, without servers that no
    /// longer exist.
    /// </summary>
    public static IReadOnlyList<RecentConnection> Distinct(IEnumerable<RecentConnection> newestFirst, Func<Guid, bool> serverExists, int count)
    {
        ArgumentNullException.ThrowIfNull(newestFirst);
        ArgumentNullException.ThrowIfNull(serverExists);
        return newestFirst.Where(r => serverExists(r.ServerId))
            .DistinctBy(r => (r.ServerId, r.Kind, r.EndpointId))
            .Take(count)
            .ToList();
    }
}
