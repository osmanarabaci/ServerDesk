using System.Globalization;
using Dapper;
using Microsoft.Data.Sqlite;
using ServerDesk.Core.Commands;
using ServerDesk.Core.Inventory;

namespace ServerDesk.Infrastructure.Inventory;

/// <summary>Command Center persistence (schema: Migrations/003_commands.sql).</summary>
public sealed class SqliteCommandRepository : ICommandRepository
{
    private const int SqliteConstraint = 19;

    private readonly SqliteDatabase _database;

    static SqliteCommandRepository() => DefaultTypeMap.MatchNamesWithUnderscores = true;

    public SqliteCommandRepository(SqliteDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    public async Task<CommandLibrary> LoadAsync(int historyLimit, CancellationToken cancellationToken = default)
    {
        var connection = await _database.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            const string sql = """
                SELECT id, kind, name, command, created_at FROM saved_commands ORDER BY name;
                SELECT id, server_id, server_name, command, source, exit_code, confirmed, at FROM command_history ORDER BY id DESC LIMIT @Limit;
                SELECT id, pattern, created_at FROM critical_patterns ORDER BY pattern;
                """;
            using var reader = await connection.QueryMultipleAsync(new CommandDefinition(sql, new { Limit = historyLimit },
                cancellationToken: cancellationToken)).ConfigureAwait(false);
            var saved = (await reader.ReadAsync<SavedRow>().ConfigureAwait(false)).Select(r => r.ToModel()).ToList();
            var history = (await reader.ReadAsync<HistoryRow>().ConfigureAwait(false)).Select(r => r.ToModel()).ToList();
            var patterns = (await reader.ReadAsync<PatternRow>().ConfigureAwait(false)).Select(r => r.ToModel()).ToList();
            return new CommandLibrary(saved, history, patterns);
        }
    }

    public Task SaveCommandAsync(SavedCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        const string sql = """
            INSERT INTO saved_commands (id, kind, name, command, created_at) VALUES (@Id, @Kind, @Name, @Command, @CreatedAt)
            ON CONFLICT (id) DO UPDATE SET name = excluded.name, command = excluded.command;
            """;
        return ExecuteAsync(sql, new
        {
            Id = Text(command.Id),
            Kind = (int)command.Kind,
            command.Name,
            command.Command,
            CreatedAt = Text(command.CreatedAt),
        }, command.Kind == SavedCommandKind.Favorite ? "Bu komut zaten favorilerde." : "Bu komutla bir şablon zaten var.", cancellationToken);
    }

    public Task DeleteCommandAsync(Guid id, CancellationToken cancellationToken = default) =>
        ExecuteAsync("DELETE FROM saved_commands WHERE id = @Id;", new { Id = Text(id) }, "", cancellationToken);

    public async Task<long> AddHistoryAsync(CommandHistoryEntry entry, int keep, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        const string sql = """
            INSERT INTO command_history (server_id, server_name, command, source, exit_code, confirmed, at)
            VALUES (@ServerId, @ServerName, @Command, @Source, @ExitCode, @Confirmed, @At);
            SELECT last_insert_rowid();
            """;
        var connection = await _database.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var id = await connection.ExecuteScalarAsync<long>(new CommandDefinition(sql, new
            {
                ServerId = entry.ServerId is { } serverId ? Text(serverId) : null,
                entry.ServerName,
                entry.Command,
                Source = (int)entry.Source,
                entry.ExitCode,
                Confirmed = entry.Confirmed ? 1 : 0,
                At = Text(entry.At),
            }, cancellationToken: cancellationToken)).ConfigureAwait(false);
            await connection.ExecuteAsync(new CommandDefinition("DELETE FROM command_history WHERE id <= @Cutoff;",
                new { Cutoff = id - keep }, cancellationToken: cancellationToken)).ConfigureAwait(false);
            return id;
        }
    }

    public async Task ClearHistoryAsync(CancellationToken cancellationToken = default)
    {
        await ExecuteAsync("DELETE FROM command_history;", null, "", cancellationToken).ConfigureAwait(false);
        _database.DeleteBackups(); // a copy from before an upgrade still has the history
    }

    public Task SavePatternAsync(CriticalPattern pattern, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        return ExecuteAsync("INSERT INTO critical_patterns (id, pattern, created_at) VALUES (@Id, @Pattern, @CreatedAt);",
            new { Id = Text(pattern.Id), pattern.Pattern, CreatedAt = Text(pattern.CreatedAt) },
            $"“{pattern.Pattern}” kuralı zaten var.", cancellationToken);
    }

    public Task DeletePatternAsync(Guid id, CancellationToken cancellationToken = default) =>
        ExecuteAsync("DELETE FROM critical_patterns WHERE id = @Id;", new { Id = Text(id) }, "", cancellationToken);

    private async Task ExecuteAsync(string sql, object? parameters, string conflictMessage, CancellationToken cancellationToken)
    {
        var connection = await _database.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            try
            {
                await connection.ExecuteAsync(new CommandDefinition(sql, parameters, cancellationToken: cancellationToken)).ConfigureAwait(false);
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteConstraint)
            {
                throw new InventoryConflictException(conflictMessage, ex);
            }
        }
    }

    private static string Text(Guid id) => id.ToString("D", CultureInfo.InvariantCulture);

    private static string Text(DateTimeOffset value) => value.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseTime(string text) =>
        DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private sealed class SavedRow
    {
        public string Id { get; set; } = "";
        public long Kind { get; set; }
        public string Name { get; set; } = "";
        public string Command { get; set; } = "";
        public string CreatedAt { get; set; } = "";

        public SavedCommand ToModel() =>
            new(Guid.Parse(Id, CultureInfo.InvariantCulture), (SavedCommandKind)Kind, Name, Command, ParseTime(CreatedAt));
    }

    private sealed class HistoryRow
    {
        public long Id { get; set; }
        public string? ServerId { get; set; }
        public string ServerName { get; set; } = "";
        public string Command { get; set; } = "";
        public long Source { get; set; }
        public long? ExitCode { get; set; }
        public long Confirmed { get; set; }
        public string At { get; set; } = "";

        public CommandHistoryEntry ToModel() => new(
            Id, ServerId is null ? null : Guid.Parse(ServerId, CultureInfo.InvariantCulture), ServerName, Command,
            (CommandSource)Source, ExitCode is { } code ? (int)code : null, Confirmed != 0, ParseTime(At));
    }

    private sealed class PatternRow
    {
        public string Id { get; set; } = "";
        public string Pattern { get; set; } = "";
        public string CreatedAt { get; set; } = "";

        public CriticalPattern ToModel() => new(Guid.Parse(Id, CultureInfo.InvariantCulture), Pattern, ParseTime(CreatedAt));
    }
}
