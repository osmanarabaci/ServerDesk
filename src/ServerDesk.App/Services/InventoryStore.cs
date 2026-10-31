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

    /// <exception cref="InventoryConflictException">Another user workspace uses the name.</exception>
    public async Task RenameWorkspaceAsync(Guid id, string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (Snapshot.Workspaces.FirstOrDefault(w => w.Id == id) is not { } workspace) return;
        await SaveWorkspaceAsync(workspace with { Name = name.Trim(), UpdatedAt = DateTimeOffset.Now }).ConfigureAwait(true);
    }

    public async Task DeleteWorkspaceAsync(Guid id)
    {
        await _repository.DeleteWorkspaceAsync(id).ConfigureAwait(true);
        await ReloadAsync().ConfigureAwait(true);
    }

    public async Task DeleteServerAsync(Guid id) => await DeleteServersAsync([id]).ConfigureAwait(true);

    public async Task DeleteServersAsync(IReadOnlyCollection<Guid> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        foreach (var id in ids) await _repository.DeleteServerAsync(id).ConfigureAwait(true);
        await ReloadAsync().ConfigureAwait(true);
    }

    /// <summary>Puts the servers into the group (null: ungrouped).</summary>
    public async Task MoveServersAsync(IReadOnlyCollection<Guid> ids, Guid? groupId)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var now = DateTimeOffset.Now;
        foreach (var server in Snapshot.Servers.Where(s => ids.Contains(s.Id) && s.GroupId != groupId).ToList())
            await _repository.SaveServerAsync(server with { GroupId = groupId, UpdatedAt = now }).ConfigureAwait(true);
        await ReloadAsync().ConfigureAwait(true);
    }

    /// <summary>Why the name cannot be used for a group under the parent, or null when it can.</summary>
    public string? CheckGroupName(Guid? parentId, string name, Guid? renaming = null)
    {
        ArgumentNullException.ThrowIfNull(name);
        var trimmed = name.Trim();
        if (trimmed.Length == 0) return "Bir ad girin.";
        return Snapshot.Groups.Any(g => g.ParentId == parentId && g.Id != renaming && string.Equals(g.Name, trimmed, StringComparison.OrdinalIgnoreCase))
            ? $"Bu düzeyde “{trimmed}” adlı bir grup zaten var."
            : null;
    }

    /// <exception cref="InventoryConflictException">A sibling group already uses the name.</exception>
    public async Task<ServerGroup> CreateGroupAsync(Guid? parentId, string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var order = Snapshot.Groups.Where(g => g.ParentId == parentId).Select(g => g.SortOrder + 1).DefaultIfEmpty(0).Max();
        var group = new ServerGroup(Guid.NewGuid(), parentId, name.Trim(), order);
        await _repository.SaveGroupAsync(group).ConfigureAwait(true);
        await ReloadAsync().ConfigureAwait(true);
        return group;
    }

    /// <exception cref="InventoryConflictException">A sibling group already uses the name.</exception>
    public async Task RenameGroupAsync(Guid id, string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (Snapshot.Groups.FirstOrDefault(g => g.Id == id) is not { } group) return;
        await _repository.SaveGroupAsync(group with { Name = name.Trim() }).ConfigureAwait(true);
        await ReloadAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// Deletes the group; its servers and subgroups move up to its parent (ungrouped at the top), so
    /// no server is deleted.
    /// </summary>
    /// <exception cref="InventoryConflictException">A subgroup's name is already used under the parent.</exception>
    public async Task DeleteGroupAsync(Guid id)
    {
        if (Snapshot.Groups.FirstOrDefault(g => g.Id == id) is not { } group) return;
        var children = Snapshot.Groups.Where(g => g.ParentId == id).ToList();
        if (children.FirstOrDefault(c => CheckGroupName(group.ParentId, c.Name, renaming: group.Id) is not null) is { } clash)
            throw new InventoryConflictException($"“{clash.Name}” alt grubu üst düzeyde de var; önce birini yeniden adlandırın.");

        var now = DateTimeOffset.Now;
        foreach (var server in Snapshot.Servers.Where(s => s.GroupId == id).ToList())
            await _repository.SaveServerAsync(server with { GroupId = group.ParentId, UpdatedAt = now }).ConfigureAwait(true);
        foreach (var child in children)
            await _repository.SaveGroupAsync(child with { ParentId = group.ParentId }).ConfigureAwait(true);
        await _repository.DeleteGroupAsync(id).ConfigureAwait(true);
        await ReloadAsync().ConfigureAwait(true);
    }

    /// <summary>The group and all groups below it.</summary>
    public IReadOnlySet<Guid> GroupSubtree(Guid id)
    {
        var ids = new HashSet<Guid> { id };
        for (var added = true; added;)
        {
            added = false;
            foreach (var g in Snapshot.Groups)
                if (g.ParentId is { } parent && ids.Contains(parent) && ids.Add(g.Id)) added = true;
        }
        return ids;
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
