using ServerDesk.Core.Inventory;

namespace ServerDesk.App.Services;

/// <summary>
/// The loaded inventory and its search index. Writes go to the repository first and then refresh
/// the snapshot, so the UI always shows what is stored.
/// </summary>
public sealed class InventoryStore
{
    private readonly IInventoryRepository _repository;

    public InventoryStore(IInventoryRepository repository)
    {
        ArgumentNullException.ThrowIfNull(repository);
        _repository = repository;
        Search = new InventorySearch(Snapshot);
    }

    public InventorySnapshot Snapshot { get; private set; } = new([], [], []);

    public InventorySearch Search { get; private set; }

    /// <summary>Raised on the caller's thread after every reload.</summary>
    public event EventHandler? Changed;

    public async Task ReloadAsync(CancellationToken cancellationToken = default)
    {
        Snapshot = await _repository.LoadAsync(cancellationToken).ConfigureAwait(true);
        Search = new InventorySearch(Snapshot);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public Server? Find(Guid id) => Snapshot.Servers.FirstOrDefault(s => s.Id == id);

    /// <exception cref="InventoryConflictException">The name is taken or a reference is invalid.</exception>
    public async Task SaveServerAsync(Server server)
    {
        await _repository.SaveServerAsync(server).ConfigureAwait(true);
        await ReloadAsync().ConfigureAwait(true);
    }

    /// <summary>Returns tag ids for the names, creating tags that do not exist yet (names match ignoring case).</summary>
    public async Task<IReadOnlyList<Guid>> EnsureTagsAsync(IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        var ids = new List<Guid>();
        foreach (var name in names.Select(n => n.Trim()).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var existing = Snapshot.Tags.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                existing = new Tag(Guid.NewGuid(), name, null);
                await _repository.SaveTagAsync(existing).ConfigureAwait(true);
                Snapshot = Snapshot with { Tags = [.. Snapshot.Tags, existing] };
            }
            ids.Add(existing.Id);
        }
        return ids;
    }

    /// <summary>Endpoints that use the vault credential.</summary>
    public int CountCredentialUsage(Guid credentialId) =>
        Snapshot.Servers.Sum(s => s.Endpoints.Count(e => e.CredentialId == credentialId));

    /// <summary>Clears the credential from every endpoint that uses it (before the credential is deleted).</summary>
    public async Task UnassignCredentialAsync(Guid credentialId)
    {
        foreach (var server in Snapshot.Servers.Where(s => s.Endpoints.Any(e => e.CredentialId == credentialId)).ToList())
        {
            var endpoints = server.Endpoints.Select(e => e.CredentialId == credentialId ? e with { CredentialId = null } : e).ToList();
            await _repository.SaveServerAsync(server with { Endpoints = endpoints, UpdatedAt = DateTimeOffset.Now }).ConfigureAwait(true);
        }
        await ReloadAsync().ConfigureAwait(true);
    }

    public IEnumerable<Workspace> UserWorkspaces =>
        Snapshot.Workspaces.Where(w => w.Kind == WorkspaceKind.User).OrderBy(w => w.Name, StringComparer.CurrentCultureIgnoreCase);

    public Workspace? LastLayout => Snapshot.Workspaces.FirstOrDefault(w => w.Kind == WorkspaceKind.LastLayout);

    /// <exception cref="InventoryConflictException">Another user workspace uses the name.</exception>
    public async Task SaveWorkspaceAsync(Workspace workspace)
    {
        await _repository.SaveWorkspaceAsync(workspace).ConfigureAwait(true);
        await ReloadAsync().ConfigureAwait(true);
    }

    public async Task DeleteWorkspaceAsync(Guid id)
    {
        await _repository.DeleteWorkspaceAsync(id).ConfigureAwait(true);
        await ReloadAsync().ConfigureAwait(true);
    }

    public async Task DeleteServerAsync(Guid id)
    {
        await _repository.DeleteServerAsync(id).ConfigureAwait(true);
        await ReloadAsync().ConfigureAwait(true);
    }

    public async Task ToggleFavoriteAsync(Guid id)
    {
        if (Find(id) is not { } server) return;
        await SaveServerAsync(server with { IsFavorite = !server.IsFavorite, UpdatedAt = DateTimeOffset.Now }).ConfigureAwait(true);
    }

    /// <summary>Writes a demo inventory into an empty database (Debug builds only).</summary>
    public async Task SeedSampleAsync(int count)
    {
        var sample = SampleInventory.Create(count);
        foreach (var group in sample.Groups) await _repository.SaveGroupAsync(group).ConfigureAwait(true);
        foreach (var tag in sample.Tags) await _repository.SaveTagAsync(tag).ConfigureAwait(true);
        foreach (var server in sample.Servers) await _repository.SaveServerAsync(server).ConfigureAwait(true);
        await ReloadAsync().ConfigureAwait(true);
    }
}
