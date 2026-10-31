namespace ServerDesk.Core.Inventory;

/// <summary>Deployment environment. Production protection relies on this field, not on tags.</summary>
public enum ServerEnvironment
{
    Unspecified = 0,
    Development = 1,
    Test = 2,
    Staging = 3,
    Production = 4,
}

public enum ServerOs
{
    Unknown = 0,
    Linux = 1,
    Windows = 2,
}

public enum EndpointProtocol
{
    Ssh = 1,
    Rdp = 2,
    Mssql = 3,
    PostgreSql = 4,
    MySql = 5,
}

/// <summary>A folder in the group tree. Each server sits in at most one group.</summary>
public sealed record ServerGroup(Guid Id, Guid? ParentId, string Name, int SortOrder);

public sealed record Tag(Guid Id, string Name, string? Color);

/// <summary>
/// One way to reach a server. <see cref="CredentialId"/> points into the vault; secrets never
/// live in the inventory. <see cref="Options"/> holds protocol-specific JSON (database name, domain…).
/// </summary>
public sealed record ServerEndpoint(Guid Id, EndpointProtocol Protocol, int Port, Guid? CredentialId, string? Options);

/// <summary>A server, recorded once regardless of how many protocols reach it.</summary>
public sealed record Server(
    Guid Id,
    string Name,
    string Host,
    ServerEnvironment Environment,
    ServerOs Os,
    Guid? GroupId,
    bool IsFavorite,
    string? Notes,
    IReadOnlyList<Guid> TagIds,
    IReadOnlyList<ServerEndpoint> Endpoints,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>The whole inventory, loaded at once (thousands of servers at most).</summary>
public sealed record InventorySnapshot(
    IReadOnlyList<ServerGroup> Groups,
    IReadOnlyList<Tag> Tags,
    IReadOnlyList<Server> Servers,
    IReadOnlyList<Workspace> Workspaces)
{
    public InventorySnapshot(IReadOnlyList<ServerGroup> groups, IReadOnlyList<Tag> tags, IReadOnlyList<Server> servers)
        : this(groups, tags, servers, [])
    {
    }
}

public static class EndpointDefaults
{
    public static int Port(EndpointProtocol protocol) => protocol switch
    {
        EndpointProtocol.Ssh => 22,
        EndpointProtocol.Rdp => 3389,
        EndpointProtocol.Mssql => 1433,
        EndpointProtocol.PostgreSql => 5432,
        EndpointProtocol.MySql => 3306,
        _ => throw new ArgumentOutOfRangeException(nameof(protocol)),
    };
}
