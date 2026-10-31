using Microsoft.Data.Sqlite;
using ServerDesk.Core.Commands;
using ServerDesk.Core.Inventory;
using ServerDesk.Infrastructure.Inventory;
using ServerDesk.Infrastructure.Tests.Vault;

namespace ServerDesk.Infrastructure.Tests.Inventory;

public sealed class CommandRepositoryTests : IAsyncLifetime
{
    private static readonly DateTimeOffset At = new(2026, 10, 31, 12, 0, 0, TimeSpan.FromHours(3));

    private readonly TempDirectory _temp = new();
    private readonly SqliteDatabase _database;
    private readonly SqliteCommandRepository _repository;

    public CommandRepositoryTests()
    {
        _database = new SqliteDatabase(_temp.File("serverdesk.db"));
        _repository = new SqliteCommandRepository(_database);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _database.MigrateAsync(Token);

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
        return ValueTask.CompletedTask;
    }

    private static CommandHistoryEntry Entry(string command, int? exit = 0) =>
        new(0, Guid.NewGuid(), "PRD-APP-01", command, CommandSource.CommandCenter, exit, false, At);

    [Fact]
    public async Task NewDatabase_HasDefaultTemplates()
    {
        var library = await _repository.LoadAsync(100, Token);

        Assert.Equal(4, library.SavedCommands.Count(c => c.Kind == SavedCommandKind.Template));
        Assert.Empty(library.History);
        Assert.Empty(library.Patterns);
    }

    [Fact]
    public async Task SaveCommand_RoundTripsAndRejectsDuplicateOfSameKind()
    {
        var favorite = new SavedCommand(Guid.NewGuid(), SavedCommandKind.Favorite, "Disk", "df -h", At);
        await _repository.SaveCommandAsync(favorite, Token);
        await _repository.SaveCommandAsync(favorite with { Name = "Disk kullanımı" }, Token);

        Assert.Equal(favorite with { Name = "Disk kullanımı" },
            Assert.Single((await _repository.LoadAsync(1, Token)).SavedCommands, c => c.Kind == SavedCommandKind.Favorite));
        await Assert.ThrowsAsync<InventoryConflictException>(() =>
            _repository.SaveCommandAsync(favorite with { Id = Guid.NewGuid() }, Token));
        await _repository.SaveCommandAsync(favorite with { Id = Guid.NewGuid(), Kind = SavedCommandKind.Template }, Token);

        await _repository.DeleteCommandAsync(favorite.Id, Token);
        Assert.DoesNotContain((await _repository.LoadAsync(1, Token)).SavedCommands, c => c.Kind == SavedCommandKind.Favorite);
    }

    [Fact]
    public async Task AddHistory_KeepsNewestAndRoundTrips()
    {
        for (var i = 0; i < 7; i++) await _repository.AddHistoryAsync(Entry($"echo {i}"), keep: 5, Token);
        var interactive = new CommandHistoryEntry(0, null, "10.0.0.5", "uptime", CommandSource.Interactive, null, true, At);
        var id = await _repository.AddHistoryAsync(interactive, keep: 5, Token);

        var history = (await _repository.LoadAsync(100, Token)).History;
        Assert.Equal(5, history.Count);
        Assert.Equal(interactive with { Id = id }, history[0]);
        Assert.Equal(["uptime", "echo 6", "echo 5", "echo 4", "echo 3"], history.Select(h => h.Command));
        Assert.Equal(2, (await _repository.LoadAsync(2, Token)).History.Count);

        await _repository.ClearHistoryAsync(Token);
        Assert.Empty((await _repository.LoadAsync(100, Token)).History);
    }

    [Fact]
    public async Task Patterns_AreUniqueIgnoringCase()
    {
        var pattern = new CriticalPattern(Guid.NewGuid(), "helm uninstall", At);
        await _repository.SavePatternAsync(pattern, Token);

        await Assert.ThrowsAsync<InventoryConflictException>(() =>
            _repository.SavePatternAsync(new CriticalPattern(Guid.NewGuid(), "HELM uninstall", At), Token));
        Assert.Equal([pattern], (await _repository.LoadAsync(1, Token)).Patterns);

        await _repository.DeletePatternAsync(pattern.Id, Token);
        Assert.Empty((await _repository.LoadAsync(1, Token)).Patterns);
    }
}
