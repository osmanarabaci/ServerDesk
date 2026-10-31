namespace ServerDesk.Core.Commands;

public enum SavedCommandKind
{
    Favorite = 0,
    Template = 1,
}

/// <summary>A favorite command or a template with <c>${name}</c> placeholders.</summary>
public sealed record SavedCommand(Guid Id, SavedCommandKind Kind, string Name, string Command, DateTimeOffset CreatedAt);

public enum CommandSource
{
    /// <summary>Run from the Command Center over its own SSH channel; the exit code is known.</summary>
    CommandCenter = 0,

    /// <summary>A line entered in an interactive terminal; the exit code is unknown.</summary>
    Interactive = 1,

    /// <summary>A query run in the database editor; exit code 0 = succeeded, 1 = failed.</summary>
    Database = 2,
}

/// <summary>
/// One history row. Output is never stored (it can contain secrets). <see cref="ServerName"/> is
/// a copy so rows stay readable after the server is deleted.
/// </summary>
public sealed record CommandHistoryEntry(
    long Id,
    Guid? ServerId,
    string ServerName,
    string Command,
    CommandSource Source,
    int? ExitCode,
    bool Confirmed,
    DateTimeOffset At);

/// <summary>A critical-command pattern added by the user, on top of <see cref="CriticalCommands.Rules"/>.</summary>
public sealed record CriticalPattern(Guid Id, string Pattern, DateTimeOffset CreatedAt);

public sealed record CommandLibrary(
    IReadOnlyList<SavedCommand> SavedCommands,
    IReadOnlyList<CommandHistoryEntry> History,
    IReadOnlyList<CriticalPattern> Patterns);

public interface ICommandRepository
{
    /// <summary>Saved commands, user patterns and the newest <paramref name="historyLimit"/> history rows.</summary>
    Task<CommandLibrary> LoadAsync(int historyLimit, CancellationToken cancellationToken = default);

    /// <exception cref="Inventory.InventoryConflictException">The same command is already saved as this kind.</exception>
    Task SaveCommandAsync(SavedCommand command, CancellationToken cancellationToken = default);

    Task DeleteCommandAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Appends a row and drops the oldest beyond <paramref name="keep"/>; returns the new row's id.</summary>
    Task<long> AddHistoryAsync(CommandHistoryEntry entry, int keep, CancellationToken cancellationToken = default);

    Task ClearHistoryAsync(CancellationToken cancellationToken = default);

    /// <exception cref="Inventory.InventoryConflictException">The pattern already exists.</exception>
    Task SavePatternAsync(CriticalPattern pattern, CancellationToken cancellationToken = default);

    Task DeletePatternAsync(Guid id, CancellationToken cancellationToken = default);
}
