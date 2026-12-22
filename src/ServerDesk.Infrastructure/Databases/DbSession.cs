using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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

/// <summary>A database server certificate that the system does not trust, as seen on the first connection.</summary>
public sealed record DbCertificate(string Host, int Port, string Fingerprint, string Subject);

/// <summary>
/// SQL Server's certificate is not trusted by this system. The driver cannot hand out the
/// certificate for pinning, so the user may only choose to connect without verification.
/// </summary>
public sealed class DbCertificateUntrustedException : Exception
{
    public DbCertificateUntrustedException(string message)
        : base(message)
    {
    }

    public DbCertificateUntrustedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public DbCertificateUntrustedException()
    {
    }
}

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
/// Direct connections always use TLS and never fall back to plaintext. PostgreSQL and MySQL: a
/// certificate the system trusts (CA chain and host name) is accepted; any other is checked against
/// the vault like SSH host keys (asked on first use, refused when it changes). SQL Server: the
/// system must trust the certificate, unless the user explicitly connects without verification.
/// Through an SSH tunnel the tunnel already encrypts and authenticates the server, so TLS there is
/// opportunistic and unverified.
/// </remarks>
public sealed class DbSession : IAsyncDisposable
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromMinutes(2);

    private readonly DbConnection _connection;
    private readonly SshConnection? _tunnel;
    private readonly ForwardedPortLocal? _forward;
    // The drivers run one command at a time per connection; the table list may still be loading when a query starts.
    private readonly SemaphoreSlim _busy = new(1, 1);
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

    /// <summary>How the server was authenticated, for the status line.</summary>
    public string Security { get; private set; } = "";

    private static readonly TimeSpan CertificateDecisionTimeout = TimeSpan.FromMinutes(5);

    /// <param name="verifyCertificate">
    /// Decides on a PostgreSQL/MySQL certificate the system does not trust (called on a background
    /// thread during the TLS handshake, which waits for the answer).
    /// </param>
    /// <param name="trustSqlServerCertificate">The user chose to connect to SQL Server without verifying its certificate.</param>
    /// <exception cref="DbSessionException">Unreachable, login refused, certificate refused, or the tunnel failed.</exception>
    /// <exception cref="DbCertificateUntrustedException">SQL Server's certificate is not trusted by this system.</exception>
    /// <exception cref="SshSessionException">The SSH tunnel could not connect.</exception>
    public static async Task<DbSession> OpenAsync(DbTarget target, DbTunnel? tunnel, Func<DbCertificate, Task<bool>> verifyCertificate,
        bool trustSqlServerCertificate, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(verifyCertificate);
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

            var check = new CertificateCheck(target.Host, target.Port, verifyCertificate);
            var connection = Create(target, host, port, tunneled: ssh is not null, trustSqlServerCertificate, check);
            try
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (check.Rejected && ex is DbException or IOException)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                throw new DbSessionException($"{target.Host}:{target.Port} sunucusunun sertifikasına güvenilmedi; bağlantı kurulmadı.", ex);
            }
            catch (SqlException ex) when (!trustSqlServerCertificate && ssh is null && IsCertificateFailure(ex))
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                throw new DbCertificateUntrustedException(
                    "SQL Server sertifikası bu bilgisayarın güvendiği bir sertifika otoritesince imzalanmamış (çoğu kurulumda kendinden imzalı).", ex);
            }
            catch
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            return new DbSession(target.Engine, connection, ssh, forward)
            {
                Security = ssh is not null ? "SSH tüneli"
                    : target.Engine == DbEngine.SqlServer && trustSqlServerCertificate ? "TLS · sertifika doğrulanmadı (onaylandı)"
                    : check.Pinned ? "TLS · sertifika kasada kayıtlı"
                    : "TLS · sertifika doğrulandı",
            };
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

    private static bool IsCertificateFailure(SqlException ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
            if (e is AuthenticationException || e.Message.Contains("certificate", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>
    /// TLS certificate decision for PostgreSQL/MySQL: system-trusted certificates pass; others go to
    /// the vault check, keyed by the real server address (not the tunnel's local port).
    /// </summary>
    private sealed class CertificateCheck(string host, int port, Func<DbCertificate, Task<bool>> verify)
    {
        public bool Rejected { get; private set; }

        public bool Pinned { get; private set; }

        public bool Validate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
        {
            if (certificate is null) return Reject();
            if (errors == SslPolicyErrors.None) return true;
            using var x509 = new X509Certificate2(certificate);
            var fingerprint = string.Join(':', x509.GetCertHash(HashAlgorithmName.SHA256).Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
            var decision = verify(new DbCertificate(host, port, fingerprint, x509.Subject));
            if (!decision.Wait(CertificateDecisionTimeout) || !decision.Result) return Reject();
            Pinned = true;
            return true;
        }

        private bool Reject()
        {
            Rejected = true;
            return false;
        }
    }

    private static DbConnection Create(DbTarget target, string host, int port, bool tunneled, bool trustSqlServerCertificate, CertificateCheck check) =>
        target.Engine switch
    {
        DbEngine.SqlServer => new SqlConnection(new SqlConnectionStringBuilder
        {
            DataSource = $"{host},{port.ToString(CultureInfo.InvariantCulture)}",
            UserID = target.User,
            Password = target.Password,
            InitialCatalog = target.Database ?? "",
            Encrypt = SqlConnectionEncryptOption.Mandatory,
            HostNameInCertificate = tunneled ? "" : target.Host,
            TrustServerCertificate = tunneled || trustSqlServerCertificate,
            ConnectTimeout = 15,
            ApplicationName = "ServerDesk",
            Pooling = false,
        }.ConnectionString),
        DbEngine.PostgreSql => new NpgsqlConnection(new NpgsqlConnectionStringBuilder
        {
            // Never plaintext directly; through the tunnel the server may have TLS off.
            Host = host,
            Port = port,
            Username = target.User,
            Password = target.Password,
            Database = target.Database ?? "postgres",
            SslMode = tunneled ? SslMode.Prefer : SslMode.Require,
            Timeout = 15,
            ApplicationName = "ServerDesk",
            // One long-lived connection per session; a pooled one would skip the certificate check.
            Pooling = false,
        }.ConnectionString)
        {
            SslClientAuthenticationOptionsCallback = tunneled ? null : options => options.RemoteCertificateValidationCallback = check.Validate,
        },
        _ => new MySqlConnection(new MySqlConnectionStringBuilder
        {
            Server = host,
            Port = (uint)port,
            UserID = target.User,
            Password = target.Password,
            Database = target.Database ?? "",
            SslMode = tunneled ? MySqlSslMode.Preferred : MySqlSslMode.Required,
            ConnectionTimeout = 15,
            AllowUserVariables = true,
            Pooling = false,
        }.ConnectionString)
        {
            RemoteCertificateValidationCallback = tunneled ? null : check.Validate,
        },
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
        await _busy.WaitAsync(cancellationToken).ConfigureAwait(false);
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
        catch (Exception ex) when (IsFailure(ex))
        {
            throw new DbSessionException($"Tablolar listelenemedi: {ex.Message}", ex);
        }
        finally
        {
            _busy.Release();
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
        await _busy.WaitAsync(cancellationToken).ConfigureAwait(false);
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
                var result = await ReadAsync(sql, transaction, maxRows, stopAtLimit: readOnly, cancellationToken).ConfigureAwait(false);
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
                    catch (Exception ex) when (IsFailure(ex))
                    {
                        // The batch ended the transaction itself (or the server did on error).
                    }
                    await transaction.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (IsFailure(ex) && !cancellationToken.IsCancellationRequested)
        {
            throw new DbSessionException(ex.Message, ex);
        }
        catch (Exception ex) when (IsFailure(ex))
        {
            throw new OperationCanceledException("Sorgu iptal edildi.", ex, cancellationToken);
        }
        finally
        {
            _busy.Release();
        }
    }

    /// <summary>A lost or closed connection surfaces as I/O or invalid-operation errors, not always as a DbException.</summary>
    private static bool IsFailure(Exception ex) => ex is DbException or InvalidOperationException or IOException or TimeoutException;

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

    /// <param name="stopAtLimit">
    /// Stop the query once enough rows arrived instead of receiving the rest of the table. Only for
    /// read-only runs: cancelling would also skip later statements of the text.
    /// </param>
    private async Task<QueryResult> ReadAsync(string sql, DbTransaction? transaction, int maxRows, bool stopAtLimit,
        CancellationToken cancellationToken)
    {
        var command = _connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.CommandText = sql;
            command.Transaction = transaction;
            command.CommandTimeout = (int)CommandTimeout.TotalSeconds;
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var stopped = false;
            try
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
                        for (var i = 0; i < row.Length; i++) row[i] = Cell(reader, i);
                        rows.Add(row);
                    }
                    if (truncated && stopAtLimit)
                    {
                        stopped = true;
                        command.Cancel();
                        break;
                    }
                }
                while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false));
                return new QueryResult(columns, rows, truncated, stopped ? -1 : reader.RecordsAffected, TimeSpan.Zero, false);
            }
            finally
            {
                try
                {
                    await reader.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (stopped && IsFailure(ex))
                {
                    // Our own cancel, reported while the reader closes.
                }
            }
        }
    }

    /// <summary>
    /// A value the driver cannot convert (MySQL's 0000-00-00, SQL Server geography, PostgreSQL types
    /// without a mapping) must not fail the whole result.
    /// </summary>
    private static string? Cell(DbDataReader reader, int column)
    {
        try
        {
            return Format(reader.GetValue(column));
        }
        catch (Exception ex) when (ex is InvalidCastException or NotSupportedException or FormatException or OverflowException
                                       or ArgumentException or FileNotFoundException or TypeLoadException)
        {
            return $"‹{reader.GetDataTypeName(column)}: gösterilemiyor›";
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
