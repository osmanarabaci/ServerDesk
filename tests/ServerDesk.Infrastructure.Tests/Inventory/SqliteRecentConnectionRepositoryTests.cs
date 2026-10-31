using Microsoft.Data.Sqlite;
using ServerDesk.Core.Inventory;
using ServerDesk.Infrastructure.Inventory;
using ServerDesk.Infrastructure.Tests.Vault;

namespace ServerDesk.Infrastructure.Tests.Inventory;

public sealed class SqliteRecentConnectionRepositoryTests : IAsyncLifetime
{
    private readonly TempDirectory _temp = new();
    private readonly SqliteDatabase _database;
    private readonly SqliteRecentConnectionRepository _repository;

    public SqliteRecentConnectionRepositoryTests()
    {
        _database = new SqliteDatabase(_temp.File("serverdesk.db"));
        _repository = new SqliteRecentConnectionRepository(_database);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _database.MigrateAsync(Token);

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Add_LoadsNewestFirst_AcrossOffsets_AndKeepsTheNewest()
    {
        var server = Guid.NewGuid();
        var endpoint = Guid.NewGuid();
        // 10:30 at +03:00 is 07:30 UTC: older than 09:00 at +00:00 although its text sorts later.
        await _repository.AddAsync(new RecentConnection(server, endpoint, ConnectionKind.Ssh, new DateTimeOffset(2026, 10, 31, 10, 30, 0, TimeSpan.FromHours(3))), 3, Token);
        await _repository.AddAsync(new RecentConnection(server, null, ConnectionKind.Docker, new DateTimeOffset(2026, 10, 31, 9, 0, 0, TimeSpan.Zero)), 3, Token);
        await _repository.AddAsync(new RecentConnection(server, endpoint, ConnectionKind.Rdp, new DateTimeOffset(2026, 10, 31, 9, 5, 0, TimeSpan.Zero)), 3, Token);

        var loaded = await _repository.LoadAsync(10, Token);
        Assert.Equal([ConnectionKind.Rdp, ConnectionKind.Docker, ConnectionKind.Ssh], loaded.Select(r => r.Kind));
        Assert.Equal(endpoint, loaded[0].EndpointId);
        Assert.Null(loaded[1].EndpointId);

        await _repository.AddAsync(new RecentConnection(server, null, ConnectionKind.Sftp, new DateTimeOffset(2026, 10, 31, 9, 10, 0, TimeSpan.Zero)), 3, Token);
        Assert.Equal([ConnectionKind.Sftp, ConnectionKind.Rdp, ConnectionKind.Docker], (await _repository.LoadAsync(10, Token)).Select(r => r.Kind));
    }

    [Fact]
    public void Distinct_NewestPerServerKindEndpoint_SkipsMissingServers()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var gone = Guid.NewGuid();
        var now = DateTimeOffset.Now;
        RecentConnection[] newestFirst =
        [
            new(a, null, ConnectionKind.Ssh, now),
            new(gone, null, ConnectionKind.Ssh, now.AddMinutes(-1)),
            new(a, null, ConnectionKind.Ssh, now.AddMinutes(-2)),
            new(a, null, ConnectionKind.Sftp, now.AddMinutes(-3)),
            new(b, null, ConnectionKind.Ssh, now.AddMinutes(-4)),
        ];

        var distinct = RecentConnections.Distinct(newestFirst, id => id != gone, 2);
        Assert.Equal([(a, ConnectionKind.Ssh), (a, ConnectionKind.Sftp)], distinct.Select(r => (r.ServerId, r.Kind)));
        Assert.Equal(now, distinct[0].At);
    }
}
