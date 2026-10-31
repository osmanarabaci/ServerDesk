namespace ServerDesk.Core.Inventory;

public interface IInventoryRepository
{
    Task<InventorySnapshot> LoadAsync(CancellationToken cancellationToken = default);

    /// <summary>Inserts or replaces a server with its tags and endpoints.</summary>
    /// <exception cref="InventoryConflictException">Another server already uses the name.</exception>
    Task SaveServerAsync(Server server, CancellationToken cancellationToken = default);

    /// <summary>Deletes a server with its endpoints and tag links.</summary>
    Task DeleteServerAsync(Guid serverId, CancellationToken cancellationToken = default);

    /// <exception cref="InventoryConflictException">A sibling group already uses the name.</exception>
    Task SaveGroupAsync(ServerGroup group, CancellationToken cancellationToken = default);

    /// <summary>Deletes an empty-of-subgroups group; its servers become ungrouped.</summary>
    /// <exception cref="InventoryConflictException">The group still has subgroups.</exception>
    Task DeleteGroupAsync(Guid groupId, CancellationToken cancellationToken = default);

    /// <exception cref="InventoryConflictException">Another tag already uses the name.</exception>
    Task SaveTagAsync(Tag tag, CancellationToken cancellationToken = default);

    Task DeleteTagAsync(Guid tagId, CancellationToken cancellationToken = default);

    /// <summary>Inserts or replaces a workspace with its items.</summary>
    /// <exception cref="InventoryConflictException">Another user workspace already uses the name.</exception>
    Task SaveWorkspaceAsync(Workspace workspace, CancellationToken cancellationToken = default);

    Task DeleteWorkspaceAsync(Guid workspaceId, CancellationToken cancellationToken = default);
}

/// <summary>A save or delete would break a uniqueness or structure rule of the inventory.</summary>
public sealed class InventoryConflictException : Exception
{
    public InventoryConflictException(string message)
        : base(message)
    {
    }

    public InventoryConflictException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public InventoryConflictException()
    {
    }
}
