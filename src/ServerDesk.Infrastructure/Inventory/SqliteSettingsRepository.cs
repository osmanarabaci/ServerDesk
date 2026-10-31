using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using ServerDesk.Core.Settings;

namespace ServerDesk.Infrastructure.Inventory;

/// <summary>Settings on SQLite (schema: Migrations/008_settings.sql).</summary>
public sealed class SqliteSettingsRepository : ISettingsRepository
{
    private const string Key = "app";

    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };

    private readonly SqliteDatabase _database;

    public SqliteSettingsRepository(SqliteDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    public async Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        var db = await _database.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (db.ConfigureAwait(false))
        {
            var value = await db.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
                "SELECT value FROM settings WHERE key = @Key;", new { Key }, cancellationToken: cancellationToken)).ConfigureAwait(false);
            if (value is null) return new AppSettings();
            try
            {
                return (JsonSerializer.Deserialize<AppSettings>(value, Json) ?? new AppSettings()).Normalized();
            }
            catch (JsonException)
            {
                return new AppSettings(); // a damaged value must not keep the app from starting
            }
        }
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var db = await _database.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (db.ConfigureAwait(false))
            await db.ExecuteAsync(new CommandDefinition(
                "INSERT INTO settings (key, value) VALUES (@Key, @Value) ON CONFLICT (key) DO UPDATE SET value = excluded.value;",
                new { Key, Value = JsonSerializer.Serialize(settings.Normalized(), Json) }, cancellationToken: cancellationToken)).ConfigureAwait(false);
    }
}
