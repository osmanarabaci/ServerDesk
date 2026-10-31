using Microsoft.Data.Sqlite;
using ServerDesk.Core.Health;
using ServerDesk.Core.Inventory;
using ServerDesk.Infrastructure.Health;
using ServerDesk.Infrastructure.Inventory;
using ServerDesk.Infrastructure.Ssh;
using ServerDesk.Infrastructure.Tests.Ssh;
using ServerDesk.Infrastructure.Tests.Vault;

namespace ServerDesk.Infrastructure.Tests.Health;

public sealed class HealthTests : IAsyncLifetime
{
    private readonly TempDirectory _temp = new();
    private readonly SqliteDatabase _database;
    private readonly SqliteHealthRepository _repository;

    public HealthTests()
    {
        _database = new SqliteDatabase(_temp.File("serverdesk.db"));
        _repository = new SqliteHealthRepository(_database);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _database.MigrateAsync(Token);

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task<Guid> AddServerAsync()
    {
        var now = DateTimeOffset.Now;
        var server = new Server(Guid.NewGuid(), "S-" + Guid.NewGuid().ToString("N")[..6], "10.0.0.1", ServerEnvironment.Production, ServerOs.Linux,
            null, false, null, [], [], now, now);
        await new SqliteInventoryRepository(_database).SaveServerAsync(server, Token);
        return server.Id;
    }

    [Fact]
    public async Task Samples_RoundTripInTimeOrderAndPrune()
    {
        var id = await AddServerAsync();
        var now = new DateTimeOffset(2026, 10, 31, 12, 0, 0, TimeSpan.FromHours(3));
        var reading = new HealthReading(12.5, 40, 91, "/var", 0.5, TimeSpan.FromHours(30));
        HealthSample[] samples =
        [
            HealthSample.From(id, now, reading),
            HealthSample.Reachability(id, now.AddHours(-25), true, "kimlik profili yok"),
            HealthSample.From(id, now.AddMinutes(-5).ToOffset(TimeSpan.Zero), reading with { Cpu = 90 }),
            HealthSample.From(Guid.NewGuid(), now, reading), // unknown server: skipped, not an error
        ];
        await _repository.AddAsync(samples, Token);

        var loaded = await _repository.LoadSinceAsync(now.AddHours(-24), Token);
        Assert.Equal([now.AddMinutes(-5), now], loaded.Select(s => s.At));
        Assert.Equal(samples[0] with { At = loaded[1].At }, loaded[1]);
        Assert.Equal(HealthStatus.Warning, loaded[0].Status);

        Assert.Equal(3, (await _repository.LoadSinceAsync(DateTimeOffset.MinValue, Token)).Count);
        await _repository.PruneAsync(now.AddHours(-24), Token);
        Assert.Equal(2, (await _repository.LoadSinceAsync(DateTimeOffset.MinValue, Token)).Count);
    }

    [Fact]
    public async Task DeletingServer_DeletesItsSamples()
    {
        var id = await AddServerAsync();
        await _repository.AddAsync([HealthSample.Reachability(id, DateTimeOffset.Now, false, "kapalı")], Token);

        await new SqliteInventoryRepository(_database).DeleteServerAsync(id, Token);

        Assert.Empty(await _repository.LoadSinceAsync(DateTimeOffset.MinValue, Token));
    }

    [Fact]
    public async Task Probe_AgainstTestContainer_ReadsLinuxMetrics()
    {
        var key = SshTerminalSessionTests.RequireServer();

        var reading = await HealthProbe.MeasureAsync(new SshTarget(SshTerminalSessionTests.Host, SshTerminalSessionTests.Port, "dev"),
            new SshAuth(null, File.ReadAllText(key), null), _ => Task.FromResult(true), windowsFirst: false, Token);

        Assert.InRange(reading.Cpu, 0, 100);
        Assert.InRange(reading.Memory, 0.1, 100);
        Assert.InRange(reading.Disk, 0.1, 100);
        Assert.NotNull(reading.Load1);
        Assert.True(reading.Uptime > TimeSpan.Zero);
    }

    [Fact]
    public async Task Probe_WindowsFirstOnLinux_FallsBackToLinux()
    {
        var key = SshTerminalSessionTests.RequireServer();

        var reading = await HealthProbe.MeasureAsync(new SshTarget(SshTerminalSessionTests.Host, SshTerminalSessionTests.Port, "dev"),
            new SshAuth(null, File.ReadAllText(key), null), _ => Task.FromResult(true), windowsFirst: true, Token);

        Assert.NotNull(reading.Load1); // only the Linux script reports load
    }

    [Fact]
    public async Task Probe_UntrustedHostKey_FailsWithoutAsking()
    {
        var key = SshTerminalSessionTests.RequireServer();
        var ex = await Assert.ThrowsAsync<SshSessionException>(() => HealthProbe.MeasureAsync(
            new SshTarget(SshTerminalSessionTests.Host, SshTerminalSessionTests.Port, "dev"), new SshAuth(null, File.ReadAllText(key), null),
            _ => Task.FromResult(false), windowsFirst: false, Token));
        Assert.Contains("host key", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PortOpen_ClosedPort_IsFalseQuickly()
    {
        var started = DateTime.UtcNow;
        Assert.False(await HealthProbe.PortOpenAsync("127.0.0.1", 1, TimeSpan.FromSeconds(2), Token));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(3));
    }
}
