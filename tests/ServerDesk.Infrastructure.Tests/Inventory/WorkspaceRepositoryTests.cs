using Microsoft.Data.Sqlite;
using ServerDesk.Core.Inventory;
using ServerDesk.Infrastructure.Inventory;
using ServerDesk.Infrastructure.Tests.Vault;

namespace ServerDesk.Infrastructure.Tests.Inventory;

public sealed class WorkspaceRepositoryTests : IAsyncLifetime
{
    private static readonly DateTimeOffset At = new(2026, 10, 31, 12, 0, 0, TimeSpan.Zero);

    private readonly TempDirectory _temp = new();
    private readonly SqliteDatabase _database;
    private readonly SqliteInventoryRepository _repository;
    private Server _web = null!;
    private Server _db = null!;

    public WorkspaceRepositoryTests()
    {
        _database = new SqliteDatabase(_temp.File("serverdesk.db"));
        _repository = new SqliteInventoryRepository(_database);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _database.MigrateAsync(Token);
        _web = Server("PRD-WEB-01", EndpointProtocol.Ssh, 22);
        _db = Server("PRD-DB-01", EndpointProtocol.Rdp, 3389);
        await _repository.SaveServerAsync(_web, Token);
        await _repository.SaveServerAsync(_db, Token);
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
        return ValueTask.CompletedTask;
    }

    private static Server Server(string name, EndpointProtocol protocol, int port) => new(
        Guid.NewGuid(), name, "10.0.0.1", ServerEnvironment.Production, ServerOs.Linux, null, false, null, [],
        [new ServerEndpoint(Guid.NewGuid(), protocol, port, null, null)], At, At);

    private Workspace Sample(string name = "Ödeme olayı") => new(
        Guid.NewGuid(), name, "web + db", WorkspaceKind.User, IsSplit: true,
        [
            new WorkspaceItem(_web.Id, _web.Endpoints[0].Id, 0, true, null),
            new WorkspaceItem(_db.Id, _db.Endpoints[0].Id, 1, false, "1920x1080"),
        ], At);

    [Fact]
    public async Task Migration_IncludesWorkspaces()
    {
        Assert.True(SqliteDatabase.LatestVersion >= 2);
        await using var connection = await _database.OpenAsync(Token);
        Assert.Equal(SqliteDatabase.LatestVersion, await SqliteDatabase.UserVersionAsync(connection, Token));
    }

    [Fact]
    public async Task SaveWorkspace_ThenLoad_RoundTripsItemsInOrder()
    {
        var workspace = Sample();
        await _repository.SaveWorkspaceAsync(workspace, Token);

        var loaded = Assert.Single((await _repository.LoadAsync(Token)).Workspaces);

        Assert.Equal(workspace with { Items = loaded.Items }, loaded);
        Assert.Equal(workspace.Items, loaded.Items);
    }

    [Fact]
    public async Task SavingServer_KeepsWorkspaceItems()
    {
        await _repository.SaveWorkspaceAsync(Sample(), Token);

        await _repository.SaveServerAsync(_web with { Name = "PRD-WEB-01a" }, Token);

        Assert.Equal(2, Assert.Single((await _repository.LoadAsync(Token)).Workspaces).Items.Count);
    }

    [Fact]
    public async Task DeletingServer_RemovesItsItems()
    {
        await _repository.SaveWorkspaceAsync(Sample(), Token);

        await _repository.DeleteServerAsync(_db.Id, Token);

        var item = Assert.Single(Assert.Single((await _repository.LoadAsync(Token)).Workspaces).Items);
        Assert.Equal(_web.Id, item.ServerId);
    }

    [Fact]
    public async Task UserWorkspaceNames_AreUniqueIgnoringCase_LastLayoutIsNot()
    {
        await _repository.SaveWorkspaceAsync(Sample("Gece nöbeti"), Token);

        await Assert.ThrowsAsync<InventoryConflictException>(() => _repository.SaveWorkspaceAsync(Sample("GECE NÖBETI") with { Name = "gece nöbeti" }, Token));
        await _repository.SaveWorkspaceAsync(Sample("gece nöbeti") with { Kind = WorkspaceKind.LastLayout, Id = Workspace.LastLayoutId }, Token);

        Assert.Equal(2, (await _repository.LoadAsync(Token)).Workspaces.Count);
    }

    [Fact]
    public async Task DeleteWorkspace_RemovesIt()
    {
        var workspace = Sample();
        await _repository.SaveWorkspaceAsync(workspace, Token);

        await _repository.DeleteWorkspaceAsync(workspace.Id, Token);

        Assert.Empty((await _repository.LoadAsync(Token)).Workspaces);
    }
}
