using System.Diagnostics;
using Dapper;
using Microsoft.Data.Sqlite;
using ServerDesk.Core.Inventory;
using ServerDesk.Infrastructure.Inventory;
using ServerDesk.Infrastructure.Tests.Vault;

namespace ServerDesk.Infrastructure.Tests.Inventory;

public sealed class SqliteInventoryRepositoryTests : IAsyncLifetime
{
    private static readonly DateTimeOffset At = new(2026, 10, 31, 12, 0, 0, TimeSpan.FromHours(3));

    private readonly TempDirectory _temp = new();
    private readonly SqliteDatabase _database;
    private readonly SqliteInventoryRepository _repository;

    public SqliteInventoryRepositoryTests()
    {
        _database = new SqliteDatabase(_temp.File("serverdesk.db"));
        _repository = new SqliteInventoryRepository(_database);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _database.MigrateAsync(Token);

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools(); // release file handles so the folder can be deleted
        _temp.Dispose();
        return ValueTask.CompletedTask;
    }

    private static Server NewServer(string name, Guid? groupId = null, IReadOnlyList<Guid>? tags = null,
        IReadOnlyList<ServerEndpoint>? endpoints = null) => new(
        Guid.NewGuid(), name, "10.0.0.1", ServerEnvironment.Production, ServerOs.Linux, groupId, false, null,
        tags ?? [], endpoints ?? [new ServerEndpoint(Guid.NewGuid(), EndpointProtocol.Ssh, 22, null, null)], At, At);

    private async Task<long> CountAsync(string table)
    {
        await using var connection = await _database.OpenAsync(Token);
        return await connection.ExecuteScalarAsync<long>($"SELECT count(*) FROM {table};");
    }

    [Fact]
    public async Task Migrate_SetsLatestVersionAndIsIdempotent()
    {
        await _database.MigrateAsync(Token);

        await using var connection = await _database.OpenAsync(Token);
        Assert.Equal(SqliteDatabase.LatestVersion, await SqliteDatabase.UserVersionAsync(connection, Token));
    }

    [Fact]
    public async Task Migrate_DatabaseFromNewerBuild_Throws()
    {
        await using (var connection = await _database.OpenAsync(Token))
            await connection.ExecuteAsync("PRAGMA user_version = 99;");

        await Assert.ThrowsAsync<InvalidOperationException>(() => _database.MigrateAsync(Token));
    }

    [Fact]
    public async Task SaveServer_ThenLoad_RoundTripsAllFields()
    {
        var group = new ServerGroup(Guid.NewGuid(), null, "Müşteri A", 0);
        var tag = new Tag(Guid.NewGuid(), "kritik", "#ff0000");
        await _repository.SaveGroupAsync(group, Token);
        await _repository.SaveTagAsync(tag, Token);
        var credentialId = Guid.NewGuid();
        var server = NewServer("PRD-DB-01", group.Id, [tag.Id], [
            new ServerEndpoint(Guid.NewGuid(), EndpointProtocol.Ssh, 2222, credentialId, null),
            new ServerEndpoint(Guid.NewGuid(), EndpointProtocol.PostgreSql, 5432, null, """{"database":"app"}"""),
        ]) with { Os = ServerOs.Windows, IsFavorite = true, Notes = "ist veri merkezi", Environment = ServerEnvironment.Staging };

        await _repository.SaveServerAsync(server, Token);
        var loaded = Assert.Single((await _repository.LoadAsync(Token)).Servers);

        Assert.Equal(server with { TagIds = loaded.TagIds, Endpoints = loaded.Endpoints }, loaded);
        Assert.Equal(server.TagIds, loaded.TagIds);
        Assert.Equal(server.Endpoints, loaded.Endpoints);
        Assert.Equal(TimeSpan.FromHours(3), loaded.CreatedAt.Offset);
    }

    [Fact]
    public async Task SaveServer_Again_ReplacesTagsAndEndpoints()
    {
        var tagA = new Tag(Guid.NewGuid(), "a", null);
        var tagB = new Tag(Guid.NewGuid(), "b", null);
        await _repository.SaveTagAsync(tagA, Token);
        await _repository.SaveTagAsync(tagB, Token);
        var server = NewServer("APP-01", tags: [tagA.Id]);
        await _repository.SaveServerAsync(server, Token);

        var rdp = new ServerEndpoint(Guid.NewGuid(), EndpointProtocol.Rdp, 3389, null, null);
        await _repository.SaveServerAsync(server with { Name = "APP-01-renamed", TagIds = [tagB.Id], Endpoints = [rdp] }, Token);

        var loaded = Assert.Single((await _repository.LoadAsync(Token)).Servers);
        Assert.Equal("APP-01-renamed", loaded.Name);
        Assert.Equal([tagB.Id], loaded.TagIds);
        Assert.Equal([rdp], loaded.Endpoints);
    }

    [Fact]
    public async Task SaveServer_DuplicateNameIgnoringCase_Conflicts()
    {
        await _repository.SaveServerAsync(NewServer("PRD-APP-01"), Token);

        var ex = await Assert.ThrowsAsync<InventoryConflictException>(() =>
            _repository.SaveServerAsync(NewServer("prd-app-01"), Token));
        Assert.Contains("prd-app-01", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SaveServer_UnknownGroup_ConflictsAndSavesNothing()
    {
        await Assert.ThrowsAsync<InventoryConflictException>(() =>
            _repository.SaveServerAsync(NewServer("APP-01", groupId: Guid.NewGuid()), Token));

        Assert.Equal(0, await CountAsync("servers"));
        Assert.Equal(0, await CountAsync("endpoints"));
    }

    [Fact]
    public async Task SaveServer_SameProtocolAndPortTwice_Conflicts()
    {
        var ssh = new ServerEndpoint(Guid.NewGuid(), EndpointProtocol.Ssh, 22, null, null);
        await Assert.ThrowsAsync<InventoryConflictException>(() =>
            _repository.SaveServerAsync(NewServer("APP-01", endpoints: [ssh, ssh with { Id = Guid.NewGuid() }]), Token));
    }

    [Fact]
    public async Task DeleteServer_RemovesEndpointsAndTagLinks()
    {
        var tag = new Tag(Guid.NewGuid(), "t", null);
        await _repository.SaveTagAsync(tag, Token);
        var server = NewServer("APP-01", tags: [tag.Id]);
        await _repository.SaveServerAsync(server, Token);

        await _repository.DeleteServerAsync(server.Id, Token);

        Assert.Equal(0, await CountAsync("servers"));
        Assert.Equal(0, await CountAsync("endpoints"));
        Assert.Equal(0, await CountAsync("server_tags"));
        Assert.Equal(1, await CountAsync("tags"));
    }

    [Fact]
    public async Task DeleteGroup_UngroupsItsServers()
    {
        var group = new ServerGroup(Guid.NewGuid(), null, "G", 0);
        await _repository.SaveGroupAsync(group, Token);
        await _repository.SaveServerAsync(NewServer("APP-01", group.Id), Token);

        await _repository.DeleteGroupAsync(group.Id, Token);

        var snapshot = await _repository.LoadAsync(Token);
        Assert.Empty(snapshot.Groups);
        Assert.Null(Assert.Single(snapshot.Servers).GroupId);
    }

    [Fact]
    public async Task DeleteGroup_WithSubgroups_Conflicts()
    {
        var parent = new ServerGroup(Guid.NewGuid(), null, "Parent", 0);
        await _repository.SaveGroupAsync(parent, Token);
        await _repository.SaveGroupAsync(new ServerGroup(Guid.NewGuid(), parent.Id, "Child", 0), Token);

        await Assert.ThrowsAsync<InventoryConflictException>(() => _repository.DeleteGroupAsync(parent.Id, Token));
        Assert.Equal(2, await CountAsync("groups"));
    }

    [Fact]
    public async Task SaveGroup_DuplicateSiblingName_Conflicts()
    {
        var parent = new ServerGroup(Guid.NewGuid(), null, "Müşteri A", 0);
        await _repository.SaveGroupAsync(parent, Token);
        await _repository.SaveGroupAsync(new ServerGroup(Guid.NewGuid(), parent.Id, "Prod", 0), Token);

        await Assert.ThrowsAsync<InventoryConflictException>(() =>
            _repository.SaveGroupAsync(new ServerGroup(Guid.NewGuid(), parent.Id, "PROD", 1), Token));
        await Assert.ThrowsAsync<InventoryConflictException>(() =>
            _repository.SaveGroupAsync(new ServerGroup(Guid.NewGuid(), null, "Müşteri A", 1), Token));

        // Same name under another parent is fine.
        var other = new ServerGroup(Guid.NewGuid(), null, "Müşteri B", 1);
        await _repository.SaveGroupAsync(other, Token);
        await _repository.SaveGroupAsync(new ServerGroup(Guid.NewGuid(), other.Id, "Prod", 0), Token);
    }

    [Fact]
    public async Task SaveGroup_MovingUnderOwnDescendant_Conflicts()
    {
        var a = new ServerGroup(Guid.NewGuid(), null, "A", 0);
        var b = new ServerGroup(Guid.NewGuid(), a.Id, "B", 0);
        var c = new ServerGroup(Guid.NewGuid(), b.Id, "C", 0);
        foreach (var g in new[] { a, b, c }) await _repository.SaveGroupAsync(g, Token);

        await Assert.ThrowsAsync<InventoryConflictException>(() => _repository.SaveGroupAsync(a with { ParentId = c.Id }, Token));
        await Assert.ThrowsAsync<InventoryConflictException>(() => _repository.SaveGroupAsync(a with { ParentId = a.Id }, Token));
    }

    [Fact]
    public async Task DeleteTag_RemovesLinksButKeepsServers()
    {
        var tag = new Tag(Guid.NewGuid(), "t", null);
        await _repository.SaveTagAsync(tag, Token);
        await _repository.SaveServerAsync(NewServer("APP-01", tags: [tag.Id]), Token);

        await _repository.DeleteTagAsync(tag.Id, Token);

        Assert.Empty(Assert.Single((await _repository.LoadAsync(Token)).Servers).TagIds);
    }

    [Fact]
    public async Task SampleInventory_250Servers_SavesLoadsAndSearchesQuickly()
    {
        var sample = SampleInventory.Create(250);
        foreach (var group in sample.Groups) await _repository.SaveGroupAsync(group, Token);
        foreach (var tag in sample.Tags) await _repository.SaveTagAsync(tag, Token);
        foreach (var server in sample.Servers) await _repository.SaveServerAsync(server, Token);

        var stopwatch = Stopwatch.StartNew();
        var loaded = await _repository.LoadAsync(Token);
        var loadTime = stopwatch.Elapsed;

        Assert.Equal(250, loaded.Servers.Count);
        Assert.Equal(sample.Servers.Select(s => s.Name).Order(), loaded.Servers.Select(s => s.Name).Order());
        Assert.True(loadTime < TimeSpan.FromSeconds(1), $"Load took {loadTime.TotalMilliseconds} ms");

        var search = new InventorySearch(loaded);
        Assert.NotEmpty(search.Filter(new InventoryFilter("prd db")));
    }

    [Fact]
    public async Task Migrate_OlderDatabase_KeepsACopyFirst()
    {
        var path = _temp.File("old.db");
        var old = new SqliteDatabase(path);
        await old.MigrateAsync(Token);
        Assert.False(File.Exists(SqliteDatabase.BackupPath(path, SqliteDatabase.LatestVersion - 1))); // a new database has nothing to keep
        await using (var connection = await old.OpenAsync(Token))
        {
            await connection.ExecuteAsync($"DROP TABLE settings; PRAGMA user_version = {SqliteDatabase.LatestVersion - 1};");
            await connection.ExecuteAsync("CREATE TABLE marker (x INTEGER); INSERT INTO marker VALUES (42);");
        }

        await old.MigrateAsync(Token);

        var copy = new SqliteDatabase(SqliteDatabase.BackupPath(path, SqliteDatabase.LatestVersion - 1));
        await using var kept = await copy.OpenAsync(Token);
        Assert.Equal(SqliteDatabase.LatestVersion - 1, await SqliteDatabase.UserVersionAsync(kept, Token));
        Assert.Equal(42, await kept.ExecuteScalarAsync<long>("SELECT x FROM marker;"));
        var file = SqliteDatabase.BackupPath(path, SqliteDatabase.LatestVersion - 1);
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));

        // Clearing the command history also clears it from the copy; so does the next good start.
        await kept.CloseAsync();
        SqliteConnection.ClearAllPools();
        await new SqliteCommandRepository(old).ClearHistoryAsync(Token);
        Assert.False(File.Exists(file));
        await File.WriteAllTextAsync(file, "x", Token);
        await old.MigrateAsync(Token);
        Assert.False(File.Exists(file));
    }
}
