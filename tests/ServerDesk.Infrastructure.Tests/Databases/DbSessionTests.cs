using System.Net.Sockets;
using ServerDesk.Core.Databases;
using ServerDesk.Infrastructure.Databases;
using ServerDesk.Infrastructure.Ssh;
using ServerDesk.Infrastructure.Tests.Ssh;

namespace ServerDesk.Infrastructure.Tests.Databases;

/// <summary>
/// Against the test databases in tests/docker/databases (PostgreSQL 15432, MySQL 13306,
/// SQL Server 11433). Skipped when the .env password or a database is missing.
/// </summary>
public sealed class DbSessionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    internal static string? Password()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var env = Path.Combine(dir.FullName, "tests", "docker", "databases", ".env");
            if (File.Exists(env))
                return File.ReadAllLines(env).Select(l => l.Split('=', 2)).FirstOrDefault(p => p[0] == "SD_TEST_DB_PASSWORD")?[1];
        }
        return null;
    }

    internal static (int Port, string User) Endpoint(DbEngine engine) => engine switch
    {
        DbEngine.PostgreSql => (15432, "postgres"),
        DbEngine.MySql => (13306, "root"),
        _ => (11433, "sa"),
    };

    internal static async Task<DbTarget> RequireAsync(DbEngine engine)
    {
        var password = Password();
        Assert.SkipWhen(password is null, "tests/docker/databases/.env not found.");
        var (port, user) = Endpoint(engine);
        try
        {
            using var probe = new TcpClient();
            await probe.ConnectAsync("127.0.0.1", port, Token);
        }
        catch (SocketException)
        {
            Assert.Skip($"{engine} test database is not running on 127.0.0.1:{port}.");
        }
        if (engine == DbEngine.SqlServer) await EnsureSqlServerSampleAsync(password!);
        return new DbTarget(engine, "127.0.0.1", port, user, password!, "sdtest");
    }

    /// <summary>SQL Server has no init scripts in its image; create the same sample as the others.</summary>
    private static async Task EnsureSqlServerSampleAsync(string password)
    {
        await using var master = await Open(new DbTarget(DbEngine.SqlServer, "127.0.0.1", 11433, "sa", password, "master"));
        await master.ExecuteAsync("IF DB_ID('sdtest') IS NULL CREATE DATABASE sdtest;", readOnly: false, 10, Token);
        await using var db = await Open(new DbTarget(DbEngine.SqlServer, "127.0.0.1", 11433, "sa", password, "sdtest"));
        await db.ExecuteAsync("""
            IF OBJECT_ID('dbo.musteriler') IS NULL
            BEGIN
                CREATE TABLE dbo.musteriler (id int IDENTITY PRIMARY KEY, ad nvarchar(100) NOT NULL, sehir nvarchar(50) NULL, kayit date DEFAULT CAST(GETDATE() AS date));
                INSERT INTO dbo.musteriler (ad, sehir) VALUES (N'Ayşe Yılmaz', N'İstanbul'), (N'Çağrı Öztürk', N'İzmir'), (N'Gülşen Ünal', NULL);
            END;
            IF OBJECT_ID('dbo.istanbul') IS NULL EXEC('CREATE VIEW dbo.istanbul AS SELECT * FROM dbo.musteriler WHERE sehir = N''İstanbul''');
            """, readOnly: false, 10, Token);
    }

    /// <summary>Test databases use self-signed certificates: accept them, and trust SQL Server's explicitly.</summary>
    internal static Task<DbSession> Open(DbTarget target, DbTunnel? tunnel = null) =>
        DbSession.OpenAsync(target, tunnel, _ => Task.FromResult(true), trustSqlServerCertificate: true, Token);

    [Theory]
    [InlineData(DbEngine.PostgreSql)]
    [InlineData(DbEngine.MySql)]
    public async Task Tls_SelfSignedCertificate_IsAskedOnceAndCanBeRefused(DbEngine engine)
    {
        var target = await RequireAsync(engine);
        var asked = new List<DbCertificate>();

        await using (var session = await DbSession.OpenAsync(target, null, c =>
                     {
                         asked.Add(c);
                         return Task.FromResult(true);
                     }, false, Token))
        {
            Assert.Equal("TLS · sertifika kasada kayıtlı", session.Security);
        }
        var certificate = Assert.Single(asked);
        Assert.Equal(("127.0.0.1", target.Port), (certificate.Host, certificate.Port));
        Assert.Matches("^([0-9a-f]{2}:){31}[0-9a-f]{2}$", certificate.Fingerprint);

        var ex = await Assert.ThrowsAsync<DbSessionException>(() =>
            DbSession.OpenAsync(target, null, _ => Task.FromResult(false), false, Token));
        Assert.Contains("sertifikasına güvenilmedi", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tls_SqlServerSelfSigned_NeedsExplicitTrust()
    {
        var target = await RequireAsync(DbEngine.SqlServer);

        await Assert.ThrowsAsync<DbCertificateUntrustedException>(() =>
            DbSession.OpenAsync(target, null, _ => Task.FromResult(true), trustSqlServerCertificate: false, Token));

        await using var session = await Open(target);
        Assert.Equal("TLS · sertifika doğrulanmadı (onaylandı)", session.Security);
    }

    private static string Table(DbEngine engine) => engine == DbEngine.SqlServer ? "dbo.musteriler" : "musteriler";

    public static TheoryData<DbEngine> Engines => [DbEngine.PostgreSql, DbEngine.MySql, DbEngine.SqlServer];

    [Theory]
    [MemberData(nameof(Engines))]
    public async Task Open_ListsTablesAndViewsAndReadsUnicode(DbEngine engine)
    {
        await using var session = await Open(await RequireAsync(engine));

        var objects = await session.ListObjectsAsync(Token);
        Assert.Contains(objects, o => o.Name == "musteriler" && !o.IsView);
        Assert.Contains(objects, o => o.Name == "istanbul" && o.IsView);

        var result = await session.ExecuteAsync($"SELECT ad, sehir FROM {Table(engine)} ORDER BY id", readOnly: true, 1000, Token);
        Assert.Equal(["ad", "sehir"], result.Columns);
        Assert.Equal(("Ayşe Yılmaz", "İstanbul"), (result.Rows[0][0], result.Rows[0][1]));
        Assert.Null(result.Rows[2][1]);
        Assert.False(result.Truncated);
        Assert.True(result.RolledBack);
        Assert.False(string.IsNullOrEmpty(session.ServerVersion));
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public async Task ReadOnly_DoesNotKeepWritesOrDdl(DbEngine engine)
    {
        await using var session = await Open(await RequireAsync(engine));
        var view = engine == DbEngine.SqlServer ? "dbo.istanbul" : "istanbul";

        foreach (var sql in new[] { $"INSERT INTO {Table(engine)} (ad) VALUES ('yazılmamalı')", $"DROP VIEW {view}", $"DELETE FROM {Table(engine)}" })
        {
            try
            {
                await session.ExecuteAsync(sql, readOnly: true, 10, Token);
            }
            catch (DbSessionException)
            {
                // PostgreSQL and MySQL refuse; SQL Server runs it and rolls back.
            }
        }

        var count = await session.ExecuteAsync($"SELECT COUNT(*) FROM {Table(engine)} WHERE ad = 'yazılmamalı'", readOnly: true, 10, Token);
        Assert.Equal("0", count.Rows[0][0]);
        Assert.Contains((await session.ListObjectsAsync(Token)), o => o.Name == "istanbul");
        var all = await session.ExecuteAsync($"SELECT COUNT(*) FROM {Table(engine)}", readOnly: true, 10, Token);
        Assert.True(int.Parse(all.Rows[0][0]!, System.Globalization.CultureInfo.InvariantCulture) >= 3);
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public async Task ReadWrite_Persists(DbEngine engine)
    {
        await using var session = await Open(await RequireAsync(engine));
        var marker = "yazıldı-" + Guid.NewGuid().ToString("N")[..6];

        var insert = await session.ExecuteAsync($"INSERT INTO {Table(engine)} (ad) VALUES ('{marker}')", readOnly: false, 10, Token);
        Assert.Equal(1, insert.RecordsAffected);
        Assert.False(insert.RolledBack);

        var found = await session.ExecuteAsync($"SELECT COUNT(*) FROM {Table(engine)} WHERE ad = '{marker}'", readOnly: true, 10, Token);
        Assert.Equal("1", found.Rows[0][0]);
        await session.ExecuteAsync($"DELETE FROM {Table(engine)} WHERE ad = '{marker}'", readOnly: false, 10, Token);
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public async Task RowLimit_MarksTruncation(DbEngine engine)
    {
        await using var session = await Open(await RequireAsync(engine));

        var result = await session.ExecuteAsync($"SELECT * FROM {Table(engine)} ORDER BY id", readOnly: true, 2, Token);

        Assert.Equal(2, result.Rows.Count);
        Assert.True(result.Truncated);
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public async Task Cancel_StopsLongQuery(DbEngine engine)
    {
        await using var session = await Open(await RequireAsync(engine));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var sleep = engine switch
        {
            DbEngine.PostgreSql => "SELECT pg_sleep(30)",
            DbEngine.MySql => "SELECT SLEEP(30)",
            _ => "WAITFOR DELAY '00:00:30'",
        };

        var started = DateTime.UtcNow;
        cancel.CancelAfter(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.ExecuteAsync(sleep, readOnly: true, 10, cancel.Token));

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task SyntaxError_IsAFriendlyException()
    {
        await using var session = await Open(await RequireAsync(DbEngine.PostgreSql));
        var ex = await Assert.ThrowsAsync<DbSessionException>(() => session.ExecuteAsync("SELEC 1", readOnly: true, 10, Token));
        Assert.Contains("SELEC", ex.Message, StringComparison.Ordinal);

        // The session stays usable after an error.
        Assert.Equal("1", (await session.ExecuteAsync("SELECT 1", readOnly: true, 10, Token)).Rows[0][0]);
    }

    [Fact]
    public async Task WrongPassword_IsAFriendlyException()
    {
        var target = await RequireAsync(DbEngine.PostgreSql);
        var ex = await Assert.ThrowsAsync<DbSessionException>(() => Open(target with { Password = "yanlış" }));
        Assert.StartsWith("PostgreSQL bağlantısı kurulamadı", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>Through the spike's SSH container to the database on this machine (host.docker.internal).</summary>
    [Fact]
    public async Task Tunnel_ThroughSshContainer()
    {
        var target = await RequireAsync(DbEngine.PostgreSql);
        var key = SshTerminalSessionTests.RequireServer();
        var tunnel = new DbTunnel(new SshTarget(SshTerminalSessionTests.Host, SshTerminalSessionTests.Port, "dev"),
            new SshAuth(null, File.ReadAllText(key), null), _ => Task.FromResult(true), "host.docker.internal");

        await using var session = await Open(target, tunnel);

        Assert.True(session.IsTunneled);
        Assert.Equal("SSH tüneli", session.Security);
        Assert.Equal("3", (await session.ExecuteAsync("SELECT COUNT(*) FROM musteriler WHERE ad NOT LIKE 'yazıldı%'", readOnly: true, 10, Token)).Rows[0][0]);
    }

    [Fact]
    public void Format_CellValues()
    {
        Assert.Null(DbSession.Format(DBNull.Value));
        Assert.Equal("0xCAFE", DbSession.Format(new byte[] { 0xCA, 0xFE }));
        Assert.Equal("2026-10-31", DbSession.Format(new DateTime(2026, 10, 31)));
        Assert.Equal("1.5", DbSession.Format(1.5m));
        Assert.Equal("true", DbSession.Format(true));
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public async Task Execute_BigResult_StopsAtTheLimitAndTheSessionStaysUsable(DbEngine engine)
    {
        await using var session = await Open(await RequireAsync(engine));
        // Billions of rows: reading them to the end would hit the two-minute command timeout.
        var sql = engine switch
        {
            DbEngine.PostgreSql => "SELECT generate_series(1, 2000000000), repeat('x', 200)",
            DbEngine.MySql => "SELECT a.HELP_KEYWORD_ID, REPEAT('x', 200) FROM mysql.help_keyword a, mysql.help_keyword b, mysql.help_keyword c",
            _ => "SELECT a.object_id, REPLICATE('x', 200) FROM sys.all_columns a CROSS JOIN sys.all_columns b CROSS JOIN sys.all_columns c",
        };

        var result = await session.ExecuteAsync(sql, readOnly: true, 100, Token);

        Assert.Equal(100, result.Rows.Count);
        Assert.True(result.Truncated);
        Assert.True(result.Elapsed < TimeSpan.FromSeconds(30), $"took {result.Elapsed}");
        Assert.Equal("7", (await session.ExecuteAsync("SELECT 7", readOnly: true, 10, Token)).Rows[0][0]);
    }

    [Theory]
    [InlineData(DbEngine.MySql, "SELECT CAST('0000-00-00' AS DATE) AS d, 5 AS n")]
    [InlineData(DbEngine.SqlServer, "SELECT geography::Point(41, 29, 4326) AS d, 5 AS n")]
    public async Task Execute_ValueTheDriverCannotRead_DoesNotFailTheResult(DbEngine engine, string sql)
    {
        await using var session = await Open(await RequireAsync(engine));
        if (engine == DbEngine.MySql) await session.ExecuteAsync("SET SESSION sql_mode = ''", readOnly: false, 1, Token);

        var result = await session.ExecuteAsync(sql, readOnly: true, 10, Token);

        Assert.Equal("5", result.Rows[0][1]);
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public async Task ListAndExecute_AtTheSameTime_WaitForEachOther(DbEngine engine)
    {
        await using var session = await Open(await RequireAsync(engine));

        var list = session.ListObjectsAsync(Token);
        var query = session.ExecuteAsync("SELECT 1", readOnly: true, 10, Token);

        Assert.NotEmpty(await list);
        Assert.Equal("1", (await query).Rows[0][0]);
    }
}
