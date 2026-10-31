namespace ServerDesk.Core.Inventory;

public enum WorkspaceKind
{
    /// <summary>Saved and named by the user.</summary>
    User = 0,

    /// <summary>The automatically kept "last layout", offered after unlocking.</summary>
    LastLayout = 1,
}

/// <summary>One session of a workspace. <see cref="Pane"/>: 0 left, 1 right (split view).</summary>
public sealed record WorkspaceItem(Guid ServerId, Guid EndpointId, int Pane, bool IsActive, string? Options);

/// <summary>A saved arrangement of sessions (design: Workspace’ler). Holds ids only, never secrets.</summary>
public sealed record Workspace(
    Guid Id,
    string Name,
    string? Description,
    WorkspaceKind Kind,
    bool IsSplit,
    IReadOnlyList<WorkspaceItem> Items,
    DateTimeOffset UpdatedAt)
{
    /// <summary>Fixed id of the single <see cref="WorkspaceKind.LastLayout"/> row.</summary>
    public static readonly Guid LastLayoutId = new("5d0c6f3e-2b1a-4c8e-9f10-000000000001");
}

/// <summary>What restoring a workspace will open, and what it has to skip.</summary>
public sealed record WorkspacePlan(IReadOnlyList<WorkspacePlanItem> Open, int SkippedMissing, int SkippedAlreadyOpen, bool IsSplit);

public sealed record WorkspacePlanItem(Server Server, ServerEndpoint Endpoint, WorkspaceItem Item);

public static class WorkspacePlanner
{
    /// <summary>
    /// Resolves a workspace against the current inventory. Items whose server or endpoint no longer
    /// exist are skipped, as are connections that are already open (restoring adds to open tabs).
    /// </summary>
    public static WorkspacePlan Plan(Workspace workspace, InventorySnapshot inventory, IEnumerable<(Guid ServerId, Guid EndpointId)> open)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(inventory);
        var openSet = open.ToHashSet();
        var servers = inventory.Servers.ToDictionary(s => s.Id);
        var result = new List<WorkspacePlanItem>();
        int missing = 0, alreadyOpen = 0;
        foreach (var item in workspace.Items)
        {
            if (!servers.TryGetValue(item.ServerId, out var server) || server.Endpoints.FirstOrDefault(e => e.Id == item.EndpointId) is not { } endpoint)
                missing++;
            else if (!openSet.Add((item.ServerId, item.EndpointId)))
                alreadyOpen++;
            else
                result.Add(new WorkspacePlanItem(server, endpoint, item));
        }
        return new WorkspacePlan(result, missing, alreadyOpen, workspace.IsSplit && result.Any(r => r.Item.Pane == 1));
    }
}
