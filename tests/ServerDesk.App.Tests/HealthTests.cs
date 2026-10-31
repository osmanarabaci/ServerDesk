using System.Net.Sockets;
using Avalonia.Headless.XUnit;
using ServerDesk.App.ViewModels;
using ServerDesk.Core.Health;
using ServerDesk.Core.Inventory;
using ServerDesk.Core.Vault;
using ServerDesk.Infrastructure.Inventory;
using ServerDesk.Infrastructure.Ssh;

namespace ServerDesk.App.Tests;

/// <summary>Background health checks: no prompts, dashboard attention list, server list and detail.</summary>
public sealed class HealthTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Now;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<Server> AddServerAsync(ShellHarness app, string name, ServerEnvironment environment, string host, int port,
        Guid? credentialId = null, EndpointProtocol protocol = EndpointProtocol.Ssh)
    {
        var server = new Server(Guid.NewGuid(), name, host, environment, ServerOs.Linux, null, false, null, [],
            [new ServerEndpoint(Guid.NewGuid(), protocol, port, credentialId, null)], Now, Now);
        await app.Store.SaveServerAsync(server);
        return server;
    }

    [AvaloniaFact]
    public async Task Check_WithoutProfile_ChecksPortOnlyAndNeverAsks()
    {
        await using var app = await ShellHarness.StartAsync();
        var closed = await AddServerAsync(app, "PRD-KAPALI", ServerEnvironment.Production, "127.0.0.1", 1);

        var sample = await app.Health.CheckAsync(closed);

        Assert.NotNull(sample);
        Assert.Equal(HealthStatus.Unreachable, sample.Status);
        Assert.Contains("yanıt vermiyor", sample.Note, StringComparison.Ordinal);
        Assert.Null(app.Shell.Prompt);
        Assert.Equal("Erişilemiyor", HealthRules.Issue(sample));
    }

    /// <summary>A loopback listener standing in for an open RDP port.</summary>
    private static TcpListener OpenPort()
    {
        var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    [AvaloniaFact]
    public async Task Check_WindowsWithoutSsh_UsesRdpProfileForWinRmOnlyWhenPresent()
    {
        await using var app = await ShellHarness.StartAsync();
        var rdpPort = OpenPort();
        try
        {
            var port = ((System.Net.IPEndPoint)rdpPort.LocalEndpoint).Port;
            var noProfile = await AddServerAsync(app, "PRD-WIN-01", ServerEnvironment.Production, "127.0.0.1", port, protocol: EndpointProtocol.Rdp);
            var credential = new VaultCredential(Guid.NewGuid(), CredentialKind.Password, "ad", @"CORP\ops", "parola", null, null, Now, Now);
            await app.Vault.SaveCredentialAsync(credential);
            var withProfile = await AddServerAsync(app, "PRD-WIN-02", ServerEnvironment.Production, "127.0.0.1", port, credential.Id, EndpointProtocol.Rdp);
            await app.Store.SaveServerAsync(app.Store.Find(noProfile.Id)! with { Os = ServerOs.Windows });
            await app.Store.SaveServerAsync(app.Store.Find(withProfile.Id)! with { Os = ServerOs.Windows });

            var first = await app.Health.CheckAsync(app.Store.Find(noProfile.Id)!);
            Assert.Equal(HealthStatus.Online, first!.Status);
            Assert.Contains("parolalı bir kasa profili", first.Note, StringComparison.Ordinal);

            // Profile present: WinRM is tried. 5985 is closed here, but a CI Windows machine may run
            // WinRM itself and refuse the test login; either way the note says WinRM and nothing asks.
            var second = await app.Health.CheckAsync(app.Store.Find(withProfile.Id)!);
            Assert.Equal(HealthStatus.Online, second!.Status);
            Assert.Contains("WinRM", second.Note, StringComparison.Ordinal);
            Assert.DoesNotContain("parolalı bir kasa profili", second.Note, StringComparison.Ordinal);
            Assert.Null(app.Shell.Prompt);
        }
        finally
        {
            rdpPort.Stop();
        }
    }

    [AvaloniaFact]
    public async Task Check_LockedVault_DoesNothing()
    {
        await using var app = await ShellHarness.StartAsync(unlock: false);
        var server = await AddServerAsync(app, "DEV-01", ServerEnvironment.Development, "127.0.0.1", 1);

        Assert.Null(await app.Health.CheckAsync(server));
        await app.Health.ScanAllAsync();
        Assert.Null(app.Health.Latest(server.Id));
    }

    [AvaloniaFact]
    public async Task Dashboard_ListsUnreachableAndExceededServers()
    {
        await using var app = await ShellHarness.StartAsync(sampleServers: 12);
        var servers = app.Store.Snapshot.Servers;
        var reading = new HealthReading(20, 40, 50, "/", 0.3, TimeSpan.FromDays(3));
        await new SqliteHealthRepository(app.Database).AddAsync(
        [
            HealthSample.From(servers[0].Id, Now.AddMinutes(-2), reading),
            HealthSample.From(servers[1].Id, Now.AddMinutes(-2), reading with { Disk = 94, DiskMount = "/var" }),
            HealthSample.Reachability(servers[2].Id, Now.AddMinutes(-2), false, "yanıt vermiyor"),
            HealthSample.Reachability(servers[3].Id, Now.AddMinutes(-2), true, "Kasada kimlik profili yok; yalnızca port kontrol edildi"),
        ], Token);
        await app.Health.LoadAsync();
        ShellHarness.Render();

        var dashboard = app.Shell.Dashboard;
        Assert.Equal([servers[2].Name, servers[1].Name], dashboard.Attention.Select(a => a.Name));
        Assert.Equal("Disk /var doluluk %94", dashboard.Attention[1].Issue);
        var online = dashboard.Metrics.Single(m => m.Label == "Çevrimiçi");
        Assert.Equal(("3", "1 eşik aşıldı · 1 erişilemiyor"), (online.Value, online.Summary));
        Assert.StartsWith("Son tarama", dashboard.ScanText, StringComparison.Ordinal);
        app.Snapshot("70-dashboard-health");

        app.Shell.Go(Page.Servers);
        var row = app.Shell.Servers.Rows.Single(r => r.Id == servers[1].Id);
        Assert.Equal(("%20", "Eşik aşıldı"), (row.Cpu, row.StatusText));
        Assert.Equal(["%20", "%40", "%94"], row.HealthBars.Select(b => b.ValueText));
        Assert.Equal("Çevrimiçi · metrik yok", app.Shell.Servers.Rows.Single(r => r.Id == servers[3].Id).StatusText);

        dashboard.OpenAttentionCommand.Execute(dashboard.Attention[0]);
        Assert.Equal(Page.Detail, app.Shell.CurrentPage);
    }

    [AvaloniaFact]
    public async Task Scan_LimitsParallelChecksAndRecordsEveryServer()
    {
        await using var app = await ShellHarness.StartAsync();
        for (var i = 0; i < 20; i++) await AddServerAsync(app, $"S-{i:00}", ServerEnvironment.Test, "127.0.0.1", 1);

        await app.Health.ScanAllAsync();

        Assert.All(app.Store.Snapshot.Servers, s => Assert.Equal(HealthStatus.Unreachable, app.Health.Latest(s.Id)?.Status));
        Assert.False(app.Health.IsScanning);
        Assert.NotNull(app.Health.LastScanAt);
        Assert.Equal(20, (await new SqliteHealthRepository(app.Database).LoadSinceAsync(DateTimeOffset.MinValue, Token)).Count);
    }

    private static string? SpikeKey()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var key = Path.Combine(dir.FullName, "spikes", "TerminalSpike", "docker", ".keys", "id_ed25519");
            if (File.Exists(key)) return key;
        }
        return null;
    }

    /// <summary>
    /// Against the spike container: first the host key is unknown (port only, no prompt), then
    /// after trusting it the check reads real metrics. Skipped when the container is not running.
    /// </summary>
    [AvaloniaFact]
    public async Task Check_TestContainer_NeedsTrustedKeyThenReadsMetrics()
    {
        var keyPath = SpikeKey();
        Assert.SkipWhen(keyPath is null, "Spike SSH key not found.");
        try
        {
            using var probe = new TcpClient();
            await probe.ConnectAsync("127.0.0.1", 2222, Token);
        }
        catch (SocketException)
        {
            Assert.Skip("SSH test container is not running on 127.0.0.1:2222.");
        }

        await using var app = await ShellHarness.StartAsync();
        var key = File.ReadAllText(keyPath!);
        var credential = new VaultCredential(Guid.NewGuid(), CredentialKind.SshKey, "spike", "dev", null, key, null, Now, Now);
        await app.Vault.SaveCredentialAsync(credential);
        var server = await AddServerAsync(app, "DEV-SPIKE", ServerEnvironment.Development, "127.0.0.1", 2222, credential.Id);

        var first = await app.Health.CheckAsync(server);
        Assert.Equal(HealthStatus.Online, first!.Status);
        Assert.False(first.HasMetrics);
        Assert.StartsWith("Port açık. Host key henüz güvenilmedi", first.Note, StringComparison.Ordinal);
        Assert.Null(app.Shell.Prompt);

        SshHostKey? hostKey = null;
        using (var connection = new SshConnection(new SshTarget("127.0.0.1", 2222, "dev"), new SshAuth(null, key, null), k =>
               {
                   hostKey = k;
                   return Task.FromResult(true);
               }))
        {
            await connection.ConnectAsync(Token);
        }
        await app.Vault.TrustHostAsync(new KnownHost(hostKey!.Host, hostKey.Port, hostKey.Algorithm, hostKey.Fingerprint, Now));

        var second = await app.Health.CheckAsync(server);
        Assert.True(second!.HasMetrics, second.Note);
        Assert.Contains(second.Status, new[] { HealthStatus.Online, HealthStatus.Warning });

        app.Shell.OpenDetail(server.Id);
        var detail = Assert.IsType<ServerDetailViewModel>(app.Shell.CurrentContent);
        Assert.StartsWith("Uptime ", detail.UptimeText, StringComparison.Ordinal);
        Assert.Contains("load", detail.UptimeText, StringComparison.Ordinal);
        Assert.True(detail.HasCpuHistory);
        Assert.All(detail.HealthBars, b => Assert.NotEqual("—", b.ValueText));
        app.Snapshot("71-detail-health");
    }
}
