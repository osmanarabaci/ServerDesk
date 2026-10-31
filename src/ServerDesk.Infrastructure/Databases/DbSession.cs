using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Npgsql;
using Renci.SshNet;
using Renci.SshNet.Common;
using ServerDesk.Core.Databases;
using ServerDesk.Infrastructure.Ssh;

namespace ServerDesk.Infrastructure.Databases;

public sealed record DbTarget(DbEngine Engine, string Host, int Port, string User, string Password, string? Database);

/// <summary>
/// Reach the database through the server's SSH connection. <see cref="RemoteHost"/> is the address
/// as seen from that server; by default its own loopback, where databases are often bound.
/// </summary>
public sealed record DbTunnel(SshTarget Target, SshAuth Auth, Func<SshHostKey, Task<bool>> VerifyHostKey, string RemoteHost = "127.0.0.1");

/// <summary>Connecting or a query failed; the message is shown to the user.</summary>
public sealed class DbSessionException : Exception
{
    public DbSessionException(string message)
        : base(message)
    {
    }

    public DbSessionException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public DbSessionException()
    {
    }
}

/// <summary>
/// One open database connection for the query editor. Read-only runs are guarded by the engine
/// where it can (PostgreSQL and MySQL: read-only session and transaction) and always rolled back
/// (SQL Server has no read-only session, so its transaction is rolled back). This is a safety
/// layer, not a permission boundary: a batch that commits and then turns read-only off itself
/// can get through on PostgreSQL. Use an account without write rights for real protection.
/// </summary>
/// <remarks>
/// TLS is opportunistic like the engines' own tools (psql "prefer", mysql "preferred",
/// sqlcmd -C): encrypted when the server offers it, certificate not verified. The SSH tunnel is
/// the verified option.
/// </remarks>
public sealed class DbSession : IAsyncDisposable
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromMinutes(2);

    private readonly DbConnection _connection;
    private readonly SshConnection? _tunnel;
    private readonly ForwardedPortLocal? _forward;
    private bool _sessionReadOnly;

    private DbSession(DbEngine engine, DbConnection connection, SshConnection? tunnel, ForwardedPortLocal? forward)
    {
        Engine = engine;
        _connection = connection;
        _tunnel = tunnel;
        _forward = forward;
    }

    public DbEngine Engine { get; }

    public string ServerVersion => _connection.ServerVersion;

    public string? Database => _connection.Database is { Length: > 0 } db ? db : null;

    public bool IsTunneled => _tunnel is not null;

    /// <exception cref="DbSessionException">Unreachable, login refused, or the tunnel failed.</exception>
    /// <exception cref="SshSessionException">The SSH tunnel could not connect.</exception>
    public static async Task<DbSession> OpenAsync(DbTarget target, DbTunnel? tunnel, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        SshConnection? ssh = null;
        ForwardedPortLocal? forward = null;
        var host = target.Host;
        var port = target.Port;
        try
        {
            if (tunnel is not null)
            {
                ssh = new SshConnection(tunnel.Target, tunnel.Auth, tunnel.VerifyHostKey);
                await ssh.ConnectAsync(cancellationToken).ConfigureAwait(false);
                forward = new ForwardedPortLocal("127.0.0.1", 0, tunnel.RemoteHost, (uint)target.Port);
                ssh.Client.AddForwardedPort(forward);
                forward.Start();
                (host, port) = ("127.0.0.1", (int)forward.BoundPort);
            }

            var connection = Create(target, host, port);
            try
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            return new DbSession(target.Engine, connection, ssh, forward);
        }
        catch (Exception ex) when (ex is DbException or SshException or InvalidOperationException or IOException)
        {
            forward?.Dispose();
            ssh?.Dispose();
            throw new DbSessionException($"{DbSql.EngineName(target.Engine)} bağlantısı kurulamadı: {ex.Message}", ex);
        }
        catch
        {
            forward?.Dispose();
            ssh?.Dispose();
            throw;
        }
    }

    private static DbConnection Create(DbTarget target, string host, int port) => target.Engine switch
    {
        DbEngine.SqlServer => new SqlConnection(new SqlConnectionStringBuilder
        {
            DataSource = $"{host},{port.ToString(CultureInfo.InvariantCulture)}",
            UserID = target.User,
            Password = target.Password,
            InitialCatalog = target.Database ?? "",
            Encrypt = SqlConnectionEncryptOption.Mandatory,
            TrustServerCertificate = true,
            ConnectTimeout = 15,
            ApplicationName = "ServerDesk",
        }.ConnectionString),
        DbEngine.PostgreSql => new NpgsqlConnection(new NpgsqlConnectionStringBuilder
        {
            Host = host,
            Port = port,
            Username = target.User,
            Password = target.Password,
            Database = target.Database ?? "postgres",
            SslMode = SslMode.Prefer,
            Timeout = 15,
            ApplicationName = "ServerDesk",
        }.ConnectionString),
        _ => new MySqlConnection(new MySqlConnectionStringBuilder
        {
            Server = host,
            Port = (uint)port,
            UserID = target.User,
            Password = target.Password,
            Database = target.Database ?? "",
            SslMode = MySqlSslMode.Preferred,
            ConnectionTimeout = 15,
            AllowUserVariables = true,
            Pooling = false,
        }.ConnectionString),
    };

    /// <summary>Tables and views, system schemas left out.</summary>
    public async Task<IReadOnlyList<DbObject>> ListObjectsAsync(CancellationToken cancellationToken)
    {
        var sql = Engine switch
        {
            DbEngine.SqlServer => "SELECT TABLE_SCHEMA, TABLE_NAME, TABLE_TYPE FROM INFORMATION_SCHEMA.TABLES ORDER BY 1, 2",
            DbEngine.PostgreSql => "SELECT table_schema, table_name, table_type FROM information_schema.tables " +
                                   "WHERE table_schema NOT IN ('pg_catalog', 'information_schema') ORDER BY 1, 2",
            _ => "SELECT table_schema, table_name, table_type FROM information_schema.tables " +
                 "WHERE (DATABASE() IS NULL AND table_schema NOT IN ('mysql', 'information_schema', 'performance_schema', 'sys')) " +
                 "OR table_schema = DATABASE() ORDER BY 1, 2",
        };
        try
        {
            var command = _connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = sql;
                var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    var objects = new List<DbObject>();
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        objects.Add(new DbObject(reader.GetString(0), reader.GetString(1), reader.GetString(2).Contains("VIEW", StringComparison.OrdinalIgnoreCase)));
                    return objects;
                }
            }
        }
        catch (DbException ex)
        {
            throw new DbSessionException($"Tablolar listelenemedi: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Runs the SQL text and returns the first result set with columns (up to <paramref name="maxRows"/>).
    /// When <paramref name="readOnly"/> the work happens in a read-only transaction that is rolled back.
    /// </summary>
    /// <exception cref="DbSessionException">The database rejected the query.</exception>
    /// <exception cref="OperationCanceledException">Cancelled by the user.</exception>
    public async Task<QueryResult> ExecuteAsync(string sql, bool readOnly, int maxRows, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        var clock = Stopwatch.StartNew();
        try
        {
            await SetSessionReadOnlyAsync(readOnly, cancellationToken).ConfigureAwait(false);
            DbTransaction? transaction = null;
            if (readOnly)
            {
                transaction = _connection is MySqlConnection mysql
                    ? await mysql.BeginTransactionAsync(IsolationLevel.RepeatableRead, isReadOnly: true, cancellationToken).ConfigureAwait(false)
                    : await _connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                if (Engine == DbEngine.PostgreSql) await RunAsync("SET TRANSACTION READ ONLY", transaction, cancellationToken).ConfigureAwait(false);
            }
            try
            {
                var result = await ReadAsync(sql, transaction, maxRows, cancellationToken).ConfigureAwait(false);
                // MySQL answers a cancelled SLEEP() with a normal result; a cancel always wins.
                cancellationToken.ThrowIfCancellationRequested();
                return result with { Elapsed = clock.Elapsed, RolledBack = transaction is not null };
            }
            finally
            {
                if (transaction is not null)
                {
                    try
                    {
                        await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is DbException or InvalidOperationException)
                    {
                        // The batch ended the transaction itself (or the server did on error).
                    }
                    await transaction.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        catch (DbException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new DbSessionException(ex.Message, ex);
        }
        catch (DbException ex)
        {
            throw new OperationCanceledException("Sorgu iptal edildi.", ex, cancellationToken);
        }
    }

    /// <summary>PostgreSQL and MySQL keep a read-only session default too, so statements that end the transaction stay read-only.</summary>
    private async Task SetSessionReadOnlyAsync(bool readOnly, CancellationToken cancellationToken)
    {
        if (Engine == DbEngine.SqlServer || readOnly == _sessionReadOnly) return;
        var sql = (Engine, readOnly) switch
        {
            (DbEngine.PostgreSql, true) => "SET SESSION CHARACTERISTICS AS TRANSACTION READ ONLY",
            (DbEngine.PostgreSql, false) => "SET SESSION CHARACTERISTICS AS TRANSACTION READ WRITE",
            (_, true) => "SET SESSION TRANSACTION READ ONLY",
            _ => "SET SESSION TRANSACTION READ WRITE",
        };
        await RunAsync(sql, null, cancellationToken).ConfigureAwait(false);
        _sessionReadOnly = readOnly;
    }

    private async Task RunAsync(string sql, DbTransaction? transaction, CancellationToken cancellationToken)
    {
        var command = _connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.CommandText = sql;
            command.Transaction = transaction;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<QueryResult> ReadAsync(string sql, DbTransaction? transaction, int maxRows, CancellationToken cancellationToken)
    {
        var command = _connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.CommandText = sql;
            command.Transaction = transaction;
            command.CommandTimeout = (int)CommandTimeout.TotalSeconds;
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                List<string> columns = [];
                var rows = new List<string?[]>();
                var truncated = false;
                do
                {
                    if (reader.FieldCount == 0 || columns.Count > 0) continue;
                    columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        if (rows.Count == maxRows)
                        {
                            truncated = true;
                            break;
                        }
                        var row = new string?[reader.FieldCount];
                        for (var i = 0; i < row.Length; i++) row[i] = Format(reader.GetValue(i));
                        rows.Add(row);
                    }
                }
                while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false));
                return new QueryResult(columns, rows, truncated, reader.RecordsAffected, TimeSpan.Zero, false);
            }
        }
    }

    /// <summary>Display text for a cell; null stays null (shown as NULL).</summary>
    internal static string? Format(object value)
    {
        const int MaxLength = 2000;
        var text = value switch
        {
            DBNull => null,
            byte[] bytes => "0x" + Convert.ToHexString(bytes.AsSpan(0, Math.Min(bytes.Length, 64))) + (bytes.Length > 64 ? $"… ({bytes.Length} bayt)" : ""),
            DateTime dt => dt.TimeOfDay == TimeSpan.Zero ? dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : dt.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
            DateTimeOffset dto => dto.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF zzz", CultureInfo.InvariantCulture),
            DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            bool b => b ? "true" : "false",
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString(),
        };
        return text is { Length: > MaxLength } ? text[..MaxLength] + "…" : text;
    }

    public async ValueTask DisposeAsync()
    {
        await _connection.DisposeAsync().ConfigureAwait(false);
        _forward?.Dispose();
        _tunnel?.Dispose();
    }
}
