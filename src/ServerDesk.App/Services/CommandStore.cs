using ServerDesk.Core.Commands;

namespace ServerDesk.App.Services;

/// <summary>
/// The loaded Command Center library: favorites, templates, recent history and user critical
/// patterns. Writes go to the repository first, then the library reloads.
/// </summary>
public sealed class CommandStore
{
    /// <summary>History rows kept in the database and shown in the list.</summary>
    public const int HistoryLimit = 2000;

    private readonly ICommandRepository _repository;

    public CommandStore(ICommandRepository repository)
    {
        ArgumentNullException.ThrowIfNull(repository);
        _repository = repository;
    }

    public CommandLibrary Library { get; private set; } = new([], [], []);

    /// <summary>Raised on the caller's thread after every reload.</summary>
    public event EventHandler? Changed;

    /// <summary>Raised after a history row is added; the library is updated in place, not reloaded.</summary>
    public event EventHandler<CommandHistoryEntry>? HistoryAdded;

    public IEnumerable<SavedCommand> Favorites => Library.SavedCommands.Where(c => c.Kind == SavedCommandKind.Favorite);

    public IEnumerable<SavedCommand> Templates => Library.SavedCommands.Where(c => c.Kind == SavedCommandKind.Template);

    public async Task ReloadAsync()
    {
        Library = await _repository.LoadAsync(HistoryLimit).ConfigureAwait(true);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Built-in rules plus the user's patterns.</summary>
    public CriticalMatch? Check(string commandLine) => CriticalCommands.Check(commandLine, Library.Patterns.Select(p => p.Pattern));

    public bool IsFavorite(string command) => Favorites.Any(f => f.Command == command);

    public async Task AddHistoryAsync(CommandHistoryEntry entry)
    {
        // Interactive terminals add a row per Enter, so no full reload here.
        var id = await _repository.AddHistoryAsync(entry, HistoryLimit).ConfigureAwait(true);
        var added = entry with { Id = id };
        Library = Library with { History = [added, .. Library.History.Take(HistoryLimit - 1)] };
        HistoryAdded?.Invoke(this, added);
    }

    public async Task ClearHistoryAsync()
    {
        await _repository.ClearHistoryAsync().ConfigureAwait(true);
        await ReloadAsync().ConfigureAwait(true);
    }

    /// <exception cref="Core.Inventory.InventoryConflictException">The command is already saved as this kind.</exception>
    public async Task SaveCommandAsync(SavedCommand command)
    {
        await _repository.SaveCommandAsync(command).ConfigureAwait(true);
        await ReloadAsync().ConfigureAwait(true);
    }

    public async Task DeleteCommandAsync(Guid id)
    {
        await _repository.DeleteCommandAsync(id).ConfigureAwait(true);
        await ReloadAsync().ConfigureAwait(true);
    }

    /// <summary>Adds the command to favorites, or removes it when it is already there.</summary>
    public async Task ToggleFavoriteAsync(string command)
    {
        if (Favorites.FirstOrDefault(f => f.Command == command) is { } existing)
        {
            await DeleteCommandAsync(existing.Id).ConfigureAwait(true);
            return;
        }
        var name = string.Join(' ', command.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Take(2));
        await SaveCommandAsync(new SavedCommand(Guid.NewGuid(), SavedCommandKind.Favorite, name, command, DateTimeOffset.Now)).ConfigureAwait(true);
    }

    /// <exception cref="Core.Inventory.InventoryConflictException">The pattern already exists.</exception>
    public async Task AddPatternAsync(string pattern)
    {
        await _repository.SavePatternAsync(new CriticalPattern(Guid.NewGuid(), pattern.Trim(), DateTimeOffset.Now)).ConfigureAwait(true);
        await ReloadAsync().ConfigureAwait(true);
    }

    public async Task DeletePatternAsync(Guid id)
    {
        await _repository.DeletePatternAsync(id).ConfigureAwait(true);
        await ReloadAsync().ConfigureAwait(true);
    }
}
