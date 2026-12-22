using System.Reflection;
using Microsoft.Data.Sqlite;

namespace ServerDesk.Infrastructure.Inventory;

/// <summary>
/// Opens connections to the ServerDesk SQLite database and brings its schema up to date.
/// Migrations are embedded <c>Inventory/Migrations/NNN_name.sql</c> files tracked with
/// <c>PRAGMA user_version</c>; each runs in its own transaction.
/// </summary>
public sealed class SqliteDatabase
{
    private const string MigrationPrefix = "ServerDesk.Migrations.";

    private readonly string _path;
    private readonly string _connectionString;

    public SqliteDatabase(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        _path = path;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true,
            Pooling = true,
        }.ToString();
    }

    /// <summary>Highest schema version this build knows.</summary>
    public static int LatestVersion => Migrations().Max(m => m.Version);

    public async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken = default)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    /// <summary>Applies pending migrations. Refuses a database written by a newer build.</summary>
    public async Task MigrateAsync(CancellationToken cancellationToken = default)
    {
        var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await ExecuteAsync(connection, null, "PRAGMA journal_mode = WAL;", cancellationToken).ConfigureAwait(false);

            var current = await UserVersionAsync(connection, cancellationToken).ConfigureAwait(false);
            if (current > LatestVersion)
                throw new InvalidOperationException(
                    $"Veritabanı şema sürümü {current}, bu sürüm en fazla {LatestVersion} destekliyor.");

            // Upgraded by an earlier start and opening fine: the copy has done its job.
            if (current == LatestVersion) DeleteBackups();
            if (current > 0 && current < LatestVersion) await BackupAsync(connection, current, cancellationToken).ConfigureAwait(false);

            foreach (var migration in Migrations().Where(m => m.Version > current).OrderBy(m => m.Version))
            {
                var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await using (transaction.ConfigureAwait(false))
                {
                    await ExecuteAsync(connection, transaction, migration.Sql, cancellationToken).ConfigureAwait(false);
                    // PRAGMA does not accept parameters; Version is an int parsed from a resource name.
                    await ExecuteAsync(connection, transaction, $"PRAGMA user_version = {migration.Version:D};", cancellationToken)
                        .ConfigureAwait(false);
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>The copy kept before upgrading a database from schema <paramref name="version"/>.</summary>
    internal static string BackupPath(string path, int version) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{path}.v{version}.bak");

    /// <summary>
    /// Removes the copies made before upgrades. They hold everything the database held, so clearing the
    /// command history must clear them too.
    /// </summary>
    internal void DeleteBackups()
    {
        try
        {
            foreach (var backup in Directory.EnumerateFiles(Path.GetDirectoryName(Path.GetFullPath(_path))!, Path.GetFileName(_path) + ".v*.bak"))
                File.Delete(backup);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // In use; the next start tries again.
        }
    }

    /// <summary>A consistent copy (WAL included) before the schema changes, in case an upgrade goes wrong. Kept until the next start.</summary>
    private async Task BackupAsync(SqliteConnection connection, int version, CancellationToken cancellationToken)
    {
        var backup = BackupPath(_path, version);
        File.Delete(backup); // an earlier attempt
        // VACUUM INTO accepts an empty file: created first so that only this user can ever read it.
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await new FileStream(backup, options).DisposeAsync().ConfigureAwait(false);
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.CommandText = "VACUUM INTO $path;";
            command.Parameters.AddWithValue("$path", backup);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    internal static async Task<int> UserVersionAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.CommandText = "PRAGMA user_version;";
            return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private static async Task ExecuteAsync(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.Transaction = transaction;
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static IEnumerable<(int Version, string Sql)> Migrations()
    {
        var assembly = Assembly.GetExecutingAssembly();
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(MigrationPrefix, StringComparison.Ordinal)))
        {
            var file = name[MigrationPrefix.Length..];
            var version = int.Parse(file[..file.IndexOf('_', StringComparison.Ordinal)], System.Globalization.CultureInfo.InvariantCulture);
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream);
            yield return (version, reader.ReadToEnd());
        }
    }
}
