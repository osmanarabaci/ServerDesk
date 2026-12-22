using System.Net.Sockets;
using Avalonia.Headless.XUnit;
using ServerDesk.App.ViewModels;
using ServerDesk.Core.Commands;
using ServerDesk.Core.Inventory;
using ServerDesk.Core.Vault;

namespace ServerDesk.App.Tests;

/// <summary>Databases page against the PostgreSQL test database (tests/docker/databases; skipped when missing).</summary>
public sealed class DatabaseTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Now;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string? Password()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var env = Path.Combine(dir.FullName, "tests", "docker", "databases", ".env");
            if (File.Exists(env))
                return File.ReadAllLines(env).Select(l => l.Split('=', 2)).FirstOrDefault(p => p[0] == "SD_TEST_DB_PASSWORD")?[1];
        }
        return null;
    }

    /// <summary>Waits, trusting the test database's self-signed certificate when asked (and noting that it was).</summary>
    private static async Task WaitAsync(Func<bool> done, ShellHarness? app = null, List<HostKeyPromptViewModel>? asked = null)
    {
        for (var i = 0; i < 300 && !done(); i++)
        {
            if (app?.Shell.Prompt is HostKeyPromptViewModel certificate)
            {
                asked?.Add(certificate);
                certificate.TrustCommand.Execute(null);
            }
            ShellHarness.Render();
            await Task.Delay(30, Token);
        }
        ShellHarness.Render();
        Assert.True(done(), "Timed out");
    }

    private static async Task<(ShellHarness App, Server Server)> StartAsync(ServerEnvironment environment)
    {
        var password = Password();
        Assert.SkipWhen(password is null, "tests/docker/databases/.env not found.");
        try
        {
            using var probe = new TcpClient();
            await probe.ConnectAsync("127.0.0.1", 15432, Token);
        }
        catch (SocketException)
        {
            Assert.Skip("PostgreSQL test database is not running on 127.0.0.1:15432.");
        }

        var app = await ShellHarness.StartAsync();
        await app.Commands.ReloadAsync();
        var credential = new VaultCredential(Guid.NewGuid(), CredentialKind.Password, "pg", "postgres", password, null, null, Now, Now);
        await app.Vault.SaveCredentialAsync(credential);
        var server = new Server(Guid.NewGuid(), "PG-01", "127.0.0.1", environment, ServerOs.Linux, null, false, null, [],
            [new ServerEndpoint(Guid.NewGuid(), EndpointProtocol.PostgreSql, 15432, credential.Id, """{"database":"sdtest"}""")], Now, Now);
        await app.Store.SaveServerAsync(server);
        var asked = new List<HostKeyPromptViewModel>();
        await app.Shell.ConnectAsync(server, server.Endpoints[0]);
        await WaitAsync(() => app.Shell.Databases.IsConnected && app.Shell.Databases.Objects.Count > 0, app, asked); // tables are listed after connecting
        // TLS is required and the self-signed certificate was pinned through the usual trust prompt.
        var prompt = Assert.Single(asked);
        Assert.True(prompt.IsCertificate);
        Assert.Equal(15432, prompt.Port);
        Assert.Contains("sertifika kasada kayıtlı", app.Shell.Databases.ConnectionText, StringComparison.Ordinal);
        return (app, server);
    }

    [AvaloniaFact]
    public async Task OpenFromInventory_ListsTablesAndRunsReadOnlyQuery()
    {
        var (app, _) = await StartAsync(ServerEnvironment.Development);
        await using var _ = app;
        var db = app.Shell.Databases;

        Assert.Equal(Page.Databases, app.Shell.CurrentPage);
        Assert.Contains("PostgreSQL", db.ConnectionText, StringComparison.Ordinal);
        Assert.Contains(db.Objects, o => o.Name == "public.musteriler");

        db.OpenObjectCommand.Execute(db.Objects.First(o => o.Name == "public.musteriler"));
        Assert.Equal("SELECT * FROM \"public\".\"musteriler\" LIMIT 100;", db.Query);
        await db.RunCommand.ExecuteAsync(null);

        Assert.Contains("ad", db.Columns);
        Assert.Contains(db.Rows, r => r.Contains("Ayşe Yılmaz"));
        Assert.Contains("salt-okunur oturum", db.StatusText, StringComparison.Ordinal);
        app.Snapshot("80-databases");

        var entry = app.Commands.Library.History[0];
        Assert.Equal((CommandSource.Database, 0, "PG-01"), (entry.Source, entry.ExitCode!.Value, entry.ServerName));
        Assert.Equal("Veritabanı", app.Shell.Commands.History[0].SourceText);
    }

    [AvaloniaFact]
    public async Task ReadOnly_RefusesWrite_ErrorShownAndRecorded()
    {
        var (app, _) = await StartAsync(ServerEnvironment.Development);
        await using var _ = app;
        var db = app.Shell.Databases;

        db.Query = "DELETE FROM musteriler";
        await db.RunCommand.ExecuteAsync(null);

        Assert.Contains("read-only", db.StatusText, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, app.Commands.Library.History[0].ExitCode);
    }

    [AvaloniaFact]
    public async Task Production_WritesNeedServerName()
    {
        var (app, _) = await StartAsync(ServerEnvironment.Production);
        await using var _ = app;
        var db = app.Shell.Databases;
        Assert.True(db.IsProduction);

        db.ToggleReadOnlyCommand.Execute(null);
        Assert.False(db.IsReadOnly);
        db.Query = "UPDATE musteriler SET sehir = sehir WHERE id = -1";

        var running = db.RunCommand.ExecuteAsync(null);
        var confirm = Assert.IsType<CriticalConfirmViewModel>(app.Shell.Prompt);
        Assert.True(confirm.RequireTyping);
        app.Snapshot("81-databases-production");
        app.Shell.DismissCommand.Execute(null);
        await running;
        Assert.Empty(app.Commands.Library.History); // cancelled: nothing ran

        running = db.RunCommand.ExecuteAsync(null);
        confirm = Assert.IsType<CriticalConfirmViewModel>(app.Shell.Prompt);
        confirm.Typed = "PG-01";
        confirm.ConfirmCommand.Execute(null);
        await running;

        Assert.Contains("0 satır etkilendi", db.StatusText, StringComparison.Ordinal);
        Assert.Contains("Production onayı kayıtlı", db.StatusText, StringComparison.Ordinal);
        Assert.True(app.Commands.Library.History[0].Confirmed);
    }

    [AvaloniaFact]
    public async Task SqlServer_UntrustedCertificate_NeedsExplicitApproval()
    {
        var password = Password();
        Assert.SkipWhen(password is null, "tests/docker/databases/.env not found.");
        try
        {
            using var probe = new TcpClient();
            await probe.ConnectAsync("127.0.0.1", 11433, Token);
        }
        catch (SocketException)
        {
            Assert.Skip("SQL Server test database is not running on 127.0.0.1:11433.");
        }

        await using var app = await ShellHarness.StartAsync();
        var credential = new VaultCredential(Guid.NewGuid(), CredentialKind.Password, "sa", "sa", password, null, null, Now, Now);
        await app.Vault.SaveCredentialAsync(credential);
        var server = new Server(Guid.NewGuid(), "MSSQL-01", "127.0.0.1", ServerEnvironment.Development, ServerOs.Linux, null, false, null, [],
            [new ServerEndpoint(Guid.NewGuid(), EndpointProtocol.Mssql, 11433, credential.Id, """{"database":"master"}""")], Now, Now);
        await app.Store.SaveServerAsync(server);

        await app.Shell.ConnectAsync(server, server.Endpoints[0]);
        await WaitAsync(() => app.Shell.Prompt is CriticalConfirmViewModel);
        var confirm = (CriticalConfirmViewModel)app.Shell.Prompt!;
        Assert.Equal("SQL Server sertifikası doğrulanamadı", confirm.Title);
        Assert.False(confirm.RequireTyping); // Production would ask for the name
        app.Snapshot("82-databases-mssql-certificate");
        confirm.ConfirmCommand.Execute(null);

        await WaitAsync(() => app.Shell.Databases.IsConnected);
        Assert.Contains("sertifika doğrulanmadı (onaylandı)", app.Shell.Databases.ConnectionText, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task Lock_Disconnects()
    {
        var (app, _) = await StartAsync(ServerEnvironment.Development);
        await using var _ = app;

        app.Vault.Lock();
        await WaitAsync(() => !app.Shell.Databases.IsConnected);

        Assert.Null(app.Shell.Databases.SelectedConnection);
        Assert.Empty(app.Shell.Databases.Objects);
    }
}
