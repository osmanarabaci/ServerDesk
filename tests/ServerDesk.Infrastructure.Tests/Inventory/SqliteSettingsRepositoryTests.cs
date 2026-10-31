using Dapper;
using Microsoft.Data.Sqlite;
using ServerDesk.Core.Settings;
using ServerDesk.Infrastructure.Inventory;
using ServerDesk.Infrastructure.Platform;
using ServerDesk.Infrastructure.Tests.Vault;

namespace ServerDesk.Infrastructure.Tests.Inventory;

public sealed class SqliteSettingsRepositoryTests : IAsyncLifetime
{
    private readonly TempDirectory _temp = new();
    private readonly SqliteDatabase _database;
    private readonly SqliteSettingsRepository _repository;

    public SqliteSettingsRepositoryTests()
    {
        _database = new SqliteDatabase(_temp.File("serverdesk.db"));
        _repository = new SqliteSettingsRepository(_database);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _database.MigrateAsync(Token);

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task StoreRawAsync(string json)
    {
        await using var db = await _database.OpenAsync(Token);
        await db.ExecuteAsync("INSERT INTO settings (key, value) VALUES ('app', @json) ON CONFLICT (key) DO UPDATE SET value = excluded.value;", new { json });
    }

    [Fact]
    public async Task Load_WithoutStoredValue_GivesDefaults()
    {
        var settings = await _repository.LoadAsync(Token);
        Assert.Equal(new AppSettings(), settings);
        Assert.Equal(15, settings.AutoLockMinutes);
        Assert.True(settings.LockOnSleep);
    }

    [Fact]
    public async Task SaveAndLoad_RoundTrips()
    {
        var saved = new AppSettings(AutoLockMinutes: 5, LockOnSleep: false, UpdateChecks: false, HealthIntervalMinutes: 0, Theme: ThemeChoice.Dark, TerminalFontSize: 14.5);
        await _repository.SaveAsync(saved, Token);
        Assert.Equal(saved, await _repository.LoadAsync(Token));
    }

    [Fact]
    public async Task Load_DamagedOrOutOfRange_FallsBackPerValue()
    {
        await StoreRawAsync("""{"AutoLockMinutes":7,"Theme":"Dark","TerminalFontSize":99,"HealthIntervalMinutes":30}""");
        var settings = await _repository.LoadAsync(Token);
        Assert.Equal(15, settings.AutoLockMinutes); // 7 is not offered
        Assert.Equal(ThemeChoice.Dark, settings.Theme);
        Assert.Equal(AppSettings.MaxFontSize, settings.TerminalFontSize);
        Assert.Equal(30, settings.HealthIntervalMinutes);
        Assert.True(settings.UpdateChecks); // missing: default

        await StoreRawAsync("{not json");
        Assert.Equal(new AppSettings(), await _repository.LoadAsync(Token));
    }

    [Fact]
    public void ScreenLock_Query_DoesNotThrow()
    {
        // While the tests run the screen is in use; on other platforms the answer is always false.
        var locked = ScreenLock.IsLocked();
        if (!OperatingSystem.IsMacOS()) Assert.False(locked);
    }
}
