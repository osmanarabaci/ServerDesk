using System.Globalization;
using Dapper;
using Microsoft.Data.Sqlite;
using ServerDesk.Core.Inventory;

namespace ServerDesk.Infrastructure.Inventory;

/// <summary>Inventory persistence on SQLite (schema: Inventory/Migrations).</summary>
public sealed class SqliteInventoryRepository : IInventoryRepository
{
    private const int SqliteConstraint = 19;
    private const int SqliteConstraintForeignKey = 787;
    private const int SqliteConstraintUnique = 2067;

    private readonly SqliteDatabase _database;

    static SqliteInventoryRepository() => DefaultTypeMap.MatchNamesWithUnderscores = true;

    public SqliteInventoryRepository(SqliteDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    public async Task<InventorySnapshot> LoadAsync(CancellationToken cancellationToken = default)
    {
        var connection = await _database.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            const string sql = """
                SELECT id, parent_id, name, sort_order FROM groups ORDER BY sort_order, name;
                SELECT id, name, color FROM tags ORDER BY name;
                SELECT id, name, host, environment, os, group_id, is_favorite, notes, created_at, updated_at FROM servers;
                SELECT server_id, tag_id FROM server_tags;
                SELECT id, server_id, protocol, port, credential_id, options FROM endpoints ORDER BY protocol, port;
                SELECT id, name, description, kind, is_split, updated_at FROM workspaces ORDER BY name;
                SELECT workspace_id, server_id, endpoint_id, pane, is_active, options FROM workspace_items ORDER BY workspace_id, position;
                """;
            using var reader = await connection.QueryMultipleAsync(new CommandDefinition(sql, cancellationToken: cancellationToken))
                .ConfigureAwait(false);

            var groups = (await reader.ReadAsync<GroupRow>().ConfigureAwait(false)).Select(r => r.ToModel()).ToList();
            var tags = (await reader.ReadAsync<TagRow>().ConfigureAwait(false)).Select(r => r.ToModel()).ToList();
            var serverRows = (await reader.ReadAsync<ServerRow>().ConfigureAwait(false)).ToList();
            var tagLinks = (await reader.ReadAsync<ServerTagRow>().ConfigureAwait(false))
                .ToLookup(r => r.ServerId, r => Guid.Parse(r.TagId));
            var endpoints = (await reader.ReadAsync<EndpointRow>().ConfigureAwait(false))
                .ToLookup(r => r.ServerId, r => r.ToModel());

            var workspaceRows = (await reader.ReadAsync<WorkspaceRow>().ConfigureAwait(false)).ToList();
            var items = (await reader.ReadAsync<WorkspaceItemRow>().ConfigureAwait(false))
                .ToLookup(r => r.WorkspaceId, r => r.ToModel());

            var servers = serverRows
                .Select(r => r.ToModel(tagLinks[r.Id].ToList(), endpoints[r.Id].ToList()))
                .ToList();
            var workspaces = workspaceRows.Select(r => r.ToModel(items[r.Id].ToList())).ToList();
            return new InventorySnapshot(groups, tags, servers, workspaces);
        }
    }

    public Task SaveServerAsync(Server server, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        return InTransactionAsync(async (connection, transaction) =>
        {
            const string upsert = """
                INSERT INTO servers (id, name, host, environment, os, group_id, is_favorite, notes, created_at, updated_at)
                VALUES (@Id, @Name, @Host, @Environment, @Os, @GroupId, @IsFavorite, @Notes, @CreatedAt, @UpdatedAt)
                ON CONFLICT (id) DO UPDATE SET
                    name = excluded.name, host = excluded.host, environment = excluded.environment, os = excluded.os,
                    group_id = excluded.group_id, is_favorite = excluded.is_favorite, notes = excluded.notes,
                    updated_at = excluded.updated_at;
                DELETE FROM server_tags WHERE server_id = @Id;
                DELETE FROM endpoints WHERE server_id = @Id;
                """;
            var id = Text(server.Id);
            await connection.ExecuteAsync(new CommandDefinition(upsert, new
            {
                Id = id,
                server.Name,
                server.Host,
                Environment = (int)server.Environment,
                Os = (int)server.Os,
                GroupId = Text(server.GroupId),
                IsFavorite = server.IsFavorite ? 1 : 0,
                server.Notes,
                CreatedAt = Text(server.CreatedAt),
                UpdatedAt = Text(server.UpdatedAt),
            }, transaction, cancellationToken: cancellationToken)).ConfigureAwait(false);

            await connection.ExecuteAsync(new CommandDefinition(
                "INSERT INTO server_tags (server_id, tag_id) VALUES (@ServerId, @TagId);",
                server.TagIds.Distinct().Select(tagId => new { ServerId = id, TagId = Text(tagId) }),
                transaction, cancellationToken: cancellationToken)).ConfigureAwait(false);

            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO endpoints (id, server_id, protocol, port, credential_id, options)
                VALUES (@Id, @ServerId, @Protocol, @Port, @CredentialId, @Options);
                """,
                server.Endpoints.Select(e => new
                {
                    Id = Text(e.Id),
                    ServerId = id,
                    Protocol = (int)e.Protocol,
                    e.Port,
                    CredentialId = Text(e.CredentialId),
                    e.Options,
                }),
                transaction, cancellationToken: cancellationToken)).ConfigureAwait(false);
        }, error => error == SqliteConstraintUnique
            ? server.Endpoints.GroupBy(e => (e.Protocol, e.Port)).Any(g => g.Count() > 1)
                ? "Aynı protokol ve port iki kez tanımlı."
                : $"'{server.Name}' adında bir sunucu zaten var."
            : "Sunucu, var olmayan bir gruba veya etikete bağlanamaz.", cancellationToken);
    }

    public Task DeleteServerAsync(Guid serverId, CancellationToken cancellationToken = default) =>
        InTransactionAsync((connection, transaction) => connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM servers WHERE id = @Id;", new { Id = Text(serverId) }, transaction,
                cancellationToken: cancellationToken)),
            _ => "Sunucu silinemedi.", cancellationToken);

    public Task SaveGroupAsync(ServerGroup group, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(group);
        if (group.ParentId == group.Id)
            throw new InventoryConflictException("Bir grup kendi alt grubu olamaz.");

        return InTransactionAsync(async (connection, transaction) =>
        {
            if (group.ParentId is { } parent && await IsDescendantAsync(connection, transaction, parent, group.Id, cancellationToken)
                    .ConfigureAwait(false))
                throw new InventoryConflictException("Bir grup kendi alt gruplarından birinin altına taşınamaz.");

            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO groups (id, parent_id, name, sort_order) VALUES (@Id, @ParentId, @Name, @SortOrder)
                ON CONFLICT (id) DO UPDATE SET
                    parent_id = excluded.parent_id, name = excluded.name, sort_order = excluded.sort_order;
                """,
                new { Id = Text(group.Id), ParentId = Text(group.ParentId), group.Name, group.SortOrder },
                transaction, cancellationToken: cancellationToken)).ConfigureAwait(false);
        }, error => error == SqliteConstraintUnique
            ? $"Aynı yerde '{group.Name}' adında bir grup zaten var."
            : "Üst grup bulunamadı.", cancellationToken);
    }

    public Task DeleteGroupAsync(Guid groupId, CancellationToken cancellationToken = default) =>
        InTransactionAsync((connection, transaction) => connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM groups WHERE id = @Id;", new { Id = Text(groupId) }, transaction,
                cancellationToken: cancellationToken)),
            _ => "Alt grupları olan bir grup silinemez; önce alt grupları taşıyın veya silin.", cancellationToken);

    public Task SaveTagAsync(Tag tag, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tag);
        return InTransactionAsync((connection, transaction) => connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO tags (id, name, color) VALUES (@Id, @Name, @Color)
                ON CONFLICT (id) DO UPDATE SET name = excluded.name, color = excluded.color;
                """,
                new { Id = Text(tag.Id), tag.Name, tag.Color }, transaction, cancellationToken: cancellationToken)),
            _ => $"'{tag.Name}' adında bir etiket zaten var.", cancellationToken);
    }

    public Task DeleteTagAsync(Guid tagId, CancellationToken cancellationToken = default) =>
        InTransactionAsync((connection, transaction) => connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM tags WHERE id = @Id;", new { Id = Text(tagId) }, transaction,
                cancellationToken: cancellationToken)),
            _ => "Etiket silinemedi.", cancellationToken);

    public Task SaveWorkspaceAsync(Workspace workspace, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        return InTransactionAsync(async (connection, transaction) =>
        {
            var id = Text(workspace.Id);
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO workspaces (id, name, description, kind, is_split, updated_at)
                VALUES (@Id, @Name, @Description, @Kind, @IsSplit, @UpdatedAt)
                ON CONFLICT (id) DO UPDATE SET
                    name = excluded.name, description = excluded.description, kind = excluded.kind,
                    is_split = excluded.is_split, updated_at = excluded.updated_at;
                DELETE FROM workspace_items WHERE workspace_id = @Id;
                """,
                new
                {
                    Id = id,
                    workspace.Name,
                    workspace.Description,
                    Kind = (int)workspace.Kind,
                    IsSplit = workspace.IsSplit ? 1 : 0,
                    UpdatedAt = Text(workspace.UpdatedAt),
                }, transaction, cancellationToken: cancellationToken)).ConfigureAwait(false);

            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO workspace_items (workspace_id, position, server_id, endpoint_id, pane, is_active, options)
                VALUES (@WorkspaceId, @Position, @ServerId, @EndpointId, @Pane, @IsActive, @Options);
                """,
                workspace.Items.Select((item, index) => new
                {
                    WorkspaceId = id,
                    Position = index,
                    ServerId = Text(item.ServerId),
                    EndpointId = Text(item.EndpointId),
                    item.Pane,
                    IsActive = item.IsActive ? 1 : 0,
                    item.Options,
                }), transaction, cancellationToken: cancellationToken)).ConfigureAwait(false);
        }, error => error == SqliteConstraintUnique
            ? $"'{workspace.Name}' adında bir workspace zaten var."
            : "Workspace, envanterde olmayan bir sunucuya başvuruyor.", cancellationToken);
    }

    public Task DeleteWorkspaceAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        InTransactionAsync((connection, transaction) => connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM workspaces WHERE id = @Id;", new { Id = Text(workspaceId) }, transaction,
                cancellationToken: cancellationToken)),
            _ => "Workspace silinemedi.", cancellationToken);

    /// <summary>Whether <paramref name="candidate"/> is <paramref name="ancestor"/> or below it.</summary>
    private static async Task<bool> IsDescendantAsync(SqliteConnection connection, SqliteTransaction transaction,
        Guid candidate, Guid ancestor, CancellationToken cancellationToken)
    {
        const string sql = """
            WITH RECURSIVE below (id) AS (
                SELECT @Ancestor
                UNION
                SELECT g.id FROM groups g JOIN below b ON g.parent_id = b.id
            )
            SELECT EXISTS (SELECT 1 FROM below WHERE id = @Candidate);
            """;
        return await connection.ExecuteScalarAsync<bool>(new CommandDefinition(sql,
            new { Ancestor = Text(ancestor), Candidate = Text(candidate) }, transaction,
            cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    /// <summary>Runs <paramref name="work"/> in a transaction; constraint violations become <see cref="InventoryConflictException"/>.</summary>
    private async Task InTransactionAsync(Func<SqliteConnection, SqliteTransaction, Task> work,
        Func<int, string> conflictMessage, CancellationToken cancellationToken)
    {
        var connection = await _database.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                try
                {
                    await work(connection, transaction).ConfigureAwait(false);
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteConstraint)
                {
                    var extended = ex.SqliteExtendedErrorCode;
                    throw new InventoryConflictException(
                        conflictMessage(extended is SqliteConstraintUnique or SqliteConstraintForeignKey ? extended : SqliteConstraint), ex);
                }
            }
        }
    }

    private static string Text(Guid id) => id.ToString("D", CultureInfo.InvariantCulture);

    private static string? Text(Guid? id) => id?.ToString("D", CultureInfo.InvariantCulture);

    private static string Text(DateTimeOffset value) => value.ToString("O", CultureInfo.InvariantCulture);

    private static Guid? ParseGuid(string? text) => text is null ? null : Guid.Parse(text, CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseTime(string text) =>
        DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    // Dapper rows: TEXT and INTEGER columns as SQLite returns them, mapped by snake_case name.
    private sealed class GroupRow
    {
        public string Id { get; set; } = "";
        public string? ParentId { get; set; }
        public string Name { get; set; } = "";
        public long SortOrder { get; set; }

        public ServerGroup ToModel() => new(Guid.Parse(Id, CultureInfo.InvariantCulture), ParseGuid(ParentId), Name, (int)SortOrder);
    }

    private sealed class TagRow
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Color { get; set; }

        public Tag ToModel() => new(Guid.Parse(Id, CultureInfo.InvariantCulture), Name, Color);
    }

    private sealed class ServerRow
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Host { get; set; } = "";
        public long Environment { get; set; }
        public long Os { get; set; }
        public string? GroupId { get; set; }
        public long IsFavorite { get; set; }
        public string? Notes { get; set; }
        public string CreatedAt { get; set; } = "";
        public string UpdatedAt { get; set; } = "";

        public Server ToModel(IReadOnlyList<Guid> tagIds, IReadOnlyList<ServerEndpoint> endpoints) => new(
            Guid.Parse(Id, CultureInfo.InvariantCulture), Name, Host, (ServerEnvironment)Environment, (ServerOs)Os,
            ParseGuid(GroupId), IsFavorite != 0, Notes, tagIds, endpoints, ParseTime(CreatedAt), ParseTime(UpdatedAt));
    }

    private sealed class ServerTagRow
    {
        public string ServerId { get; set; } = "";
        public string TagId { get; set; } = "";
    }

    private sealed class WorkspaceRow
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Description { get; set; }
        public long Kind { get; set; }
        public long IsSplit { get; set; }
        public string UpdatedAt { get; set; } = "";

        public Workspace ToModel(IReadOnlyList<WorkspaceItem> items) => new(
            Guid.Parse(Id, CultureInfo.InvariantCulture), Name, Description, (WorkspaceKind)Kind, IsSplit != 0, items, ParseTime(UpdatedAt));
    }

    private sealed class WorkspaceItemRow
    {
        public string WorkspaceId { get; set; } = "";
        public string ServerId { get; set; } = "";
        public string EndpointId { get; set; } = "";
        public long Pane { get; set; }
        public long IsActive { get; set; }
        public string? Options { get; set; }

        public WorkspaceItem ToModel() => new(
            Guid.Parse(ServerId, CultureInfo.InvariantCulture), Guid.Parse(EndpointId, CultureInfo.InvariantCulture),
            (int)Pane, IsActive != 0, Options);
    }

    private sealed class EndpointRow
    {
        public string Id { get; set; } = "";
        public string ServerId { get; set; } = "";
        public long Protocol { get; set; }
        public long Port { get; set; }
        public string? CredentialId { get; set; }
        public string? Options { get; set; }

        public ServerEndpoint ToModel() => new(
            Guid.Parse(Id, CultureInfo.InvariantCulture), (EndpointProtocol)Protocol, (int)Port, ParseGuid(CredentialId), Options);
    }
}
