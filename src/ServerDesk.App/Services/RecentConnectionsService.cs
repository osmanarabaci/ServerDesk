using ServerDesk.Core.Inventory;

namespace ServerDesk.App.Services;

/// <summary>
/// Connections the user opened, newest first (Dashboard "Son bağlantılar", Quick Connect). Recording
/// never interrupts the connection: a storage error only drops the entry.
/// </summary>
public sealed class RecentConnectionsService
{
    private const int Loaded = 100;

    private readonly IRecentConnectionRepository _repository;
    private List<RecentConnection> _items = [];

    public RecentConnectionsService(IRecentConnectionRepository repository)
    {
        ArgumentNullException.ThrowIfNull(repository);
        _repository = repository;
    }

    /// <summary>Raised on the UI thread after a load or a new entry.</summary>
    public event EventHandler? Changed;

    /// <summary>The newest opening of each server/kind/endpoint, for servers that still exist.</summary>
    public IReadOnlyList<RecentConnection> Latest(Func<Guid, bool> serverExists, int count) =>
        RecentConnections.Distinct(_items, serverExists, count);

    public async Task LoadAsync()
    {
        try
        {
            _items = [.. await _repository.LoadAsync(Loaded).ConfigureAwait(true)];
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            _items = [];
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task RecordAsync(Guid serverId, Guid? endpointId, ConnectionKind kind)
    {
        if (serverId == Guid.Empty) return; // Quick Connect without saving
        var entry = new RecentConnection(serverId, endpointId, kind, DateTimeOffset.Now);
        _items.Insert(0, entry);
        if (_items.Count > Loaded) _items.RemoveRange(Loaded, _items.Count - Loaded);
        Changed?.Invoke(this, EventArgs.Empty);
        try
        {
            await _repository.AddAsync(entry).ConfigureAwait(true);
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            // Kept in memory for this run.
        }
    }
}
