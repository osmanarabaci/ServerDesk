using Avalonia.Headless.XUnit;
using ServerDesk.App.ViewModels;
using ServerDesk.Core.Inventory;
using ServerDesk.Core.Vault;
using ServerDesk.Infrastructure.Ssh;

namespace ServerDesk.App.Tests;

/// <summary>Connection flow up to (not including) the native terminal, which needs a real webview.</summary>
public sealed class ConnectionTests
{
    [AvaloniaFact]
    public async Task Connect_WithoutProfile_AsksForLoginAndCancelOpensNothing()
    {
        await using var app = await ShellHarness.StartAsync(sampleServers: 20);
        var server = app.Store.Snapshot.Servers.First(s => s.Endpoints.Any(e => e.Protocol == EndpointProtocol.Ssh));

        var connecting = app.Shell.ConnectAsync(server);
        var prompt = Assert.IsType<CredentialPromptViewModel>(app.Shell.ActiveSheet);
        Assert.True(prompt.AskPassword);
        app.Snapshot("30-credential-prompt");

        prompt.ConnectCommand.Execute(null);
        Assert.Equal("Kullanıcı adı gerekli.", prompt.Error);

        app.Shell.DismissCommand.Execute(null); // Esc cancels the prompt
        await connecting;

        Assert.Null(app.Shell.Prompt);
        Assert.False(app.Shell.Terminal.HasSessions);
    }

    [AvaloniaFact]
    public async Task Connect_KeyProfileWithoutUser_AsksOnlyForUser()
    {
        await using var app = await ShellHarness.StartAsync(sampleServers: 5);
        var key = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", "keys", "test_ed25519"));
        var credential = new VaultCredential(Guid.NewGuid(), CredentialKind.SshKey, "deploy", null, null, key, null, DateTimeOffset.Now, DateTimeOffset.Now);
        await app.Vault.SaveCredentialAsync(credential);
        var server = app.Store.Snapshot.Servers.First(s => s.Endpoints.Any(e => e.Protocol == EndpointProtocol.Ssh));
        var ssh = server.Endpoints.First(e => e.Protocol == EndpointProtocol.Ssh);

        var connecting = app.Shell.ConnectAsync(server, ssh with { CredentialId = credential.Id });
        var prompt = Assert.IsType<CredentialPromptViewModel>(app.Shell.ActiveSheet);
        Assert.False(prompt.AskPassword);

        prompt.CancelCommand.Execute(null);
        await connecting;
        Assert.False(app.Shell.Terminal.HasSessions);
    }

    [AvaloniaFact]
    public async Task Connect_RdpWithKeyProfile_StillAsksForPassword()
    {
        await using var app = await ShellHarness.StartAsync(sampleServers: 40);
        var key = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", "keys", "test_ed25519"));
        var credential = new VaultCredential(Guid.NewGuid(), CredentialKind.SshKey, "deploy", "Administrator", null, key, null, DateTimeOffset.Now, DateTimeOffset.Now);
        await app.Vault.SaveCredentialAsync(credential);
        var server = app.Store.Snapshot.Servers.First(s => s.Endpoints.Any(e => e.Protocol == EndpointProtocol.Rdp));
        var rdp = server.Endpoints.First(e => e.Protocol == EndpointProtocol.Rdp) with { CredentialId = credential.Id };

        var connecting = app.Shell.ConnectAsync(server, rdp);
        var prompt = Assert.IsType<CredentialPromptViewModel>(app.Shell.ActiveSheet);
        Assert.True(prompt.AskPassword);
        Assert.Equal("Administrator", prompt.Username);

        prompt.CancelCommand.Execute(null);
        await connecting;
        Assert.False(app.Shell.Terminal.HasSessions);
    }

    [AvaloniaFact]
    public async Task Connect_DatabaseEndpoint_PointsToDatabasesPage()
    {
        await using var app = await ShellHarness.StartAsync(sampleServers: 60);
        var server = app.Store.Snapshot.Servers.First(s => s.Endpoints.Any(e => e.Protocol is EndpointProtocol.PostgreSql or EndpointProtocol.Mssql));

        var endpoint = server.Endpoints.First(e => e.Protocol is EndpointProtocol.PostgreSql or EndpointProtocol.Mssql);
        await app.Shell.ConnectAsync(server, endpoint);

        Assert.Equal(Page.Databases, app.Shell.CurrentPage);
        Assert.Equal(endpoint.Id, app.Shell.Databases.SelectedConnection?.Endpoint.Id);
        Assert.IsType<CredentialPromptViewModel>(app.Shell.Prompt); // sample servers have no profile
        app.Shell.DismissCommand.Execute(null);
        Assert.False(app.Shell.Terminal.HasSessions);
    }

    [Fact]
    public void RdpUser_SplitsDomain()
    {
        Assert.Equal(("CORP", "admin"), RdpSessionViewModel.SplitDomain("CORP\\admin"));
        Assert.Equal((null, "admin@corp.local"), RdpSessionViewModel.SplitDomain("admin@corp.local"));
        Assert.Equal((null, "Administrator"), RdpSessionViewModel.SplitDomain("Administrator"));
    }

    [AvaloniaFact]
    public async Task CertificatePrompt_UsesCertificateWording()
    {
        await using var app = await ShellHarness.StartAsync();
        var prompt = new HostKeyPromptViewModel("10.0.0.244", 3389, "x509-sha256", "b0:5c:ae", new HostKeyVerdict(HostKeyStatus.Unknown, null),
            isCertificate: true, subject: "CN = CRMIST.ardsistem.com.tr");

        Assert.Equal("10.0.0.244 sunucusuna ilk kez bağlanıyorsunuz", prompt.Title);
        Assert.Contains("TLS sertifikası", prompt.Description, StringComparison.Ordinal);
        Assert.True(prompt.HasSubject);
        app.Shell.GetType().GetProperty(nameof(ShellViewModel.Prompt))!.SetValue(app.Shell, prompt);
        app.Snapshot("32-rdp-certificate");
    }

    [AvaloniaFact]
    public async Task HostKeyPrompt_UnknownAndChanged()
    {
        await using var app = await ShellHarness.StartAsync();
        var key = new SshHostKey("10.0.0.5", 22, "ssh-ed25519", "SHA256:new");

        var unknown = new HostKeyPromptViewModel(key, new HostKeyVerdict(HostKeyStatus.Unknown, null));
        Assert.Contains("ilk kez", unknown.Title, StringComparison.Ordinal);
        Assert.Equal("Güven ve bağlan", unknown.TrustLabel);

        var previous = new KnownHost("10.0.0.5", 22, "ssh-ed25519", "SHA256:old", DateTimeOffset.Now.AddDays(-30));
        var changed = new HostKeyPromptViewModel(key, new HostKeyVerdict(HostKeyStatus.Changed, previous));
        Assert.Contains("değişti", changed.Title, StringComparison.Ordinal);
        Assert.Equal("SHA256:old", changed.PreviousFingerprint);

        app.Shell.GetType().GetProperty(nameof(ShellViewModel.Prompt))!.SetValue(app.Shell, changed);
        app.Snapshot("31-host-key-changed");
        changed.RejectCommand.Execute(null);
        Assert.False(await changed.Result);
    }

    [AvaloniaFact]
    public async Task Terminal_IsObscuredWhileSheetsOrLockScreenShow()
    {
        await using var app = await ShellHarness.StartAsync();
        Assert.False(app.Shell.Terminal.IsObscured);

        app.Shell.QuickConnectCommand.Execute(null);
        Assert.True(app.Shell.Terminal.IsObscured);
        app.Shell.DismissCommand.Execute(null);
        Assert.False(app.Shell.Terminal.IsObscured);

        app.Shell.LockNowCommand.Execute(null);
        Assert.True(app.Shell.Terminal.IsObscured);
    }
}
