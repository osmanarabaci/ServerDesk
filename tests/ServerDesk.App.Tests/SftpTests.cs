using System.Net.Sockets;
using Avalonia.Headless.XUnit;
using ServerDesk.App.ViewModels;
using ServerDesk.Core.Inventory;
using ServerDesk.Core.Vault;

namespace ServerDesk.App.Tests;

/// <summary>SFTP page end to end against the spike's OpenSSH container (skipped when it is not running).</summary>
public sealed class SftpTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Now;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string? SpikeKey()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var key = Path.Combine(dir.FullName, "spikes", "TerminalSpike", "docker", ".keys", "id_ed25519");
            if (File.Exists(key)) return key;
        }
        return null;
    }

    private static async Task<string> RequireContainerAsync()
    {
        var key = SpikeKey();
        Assert.SkipWhen(key is null, "Spike SSH key not found.");
        try
        {
            using var probe = new TcpClient();
            await probe.ConnectAsync("127.0.0.1", 2222, Token);
        }
        catch (SocketException)
        {
            Assert.Skip("SSH test container is not running on 127.0.0.1:2222.");
        }
        return key!;
    }

    /// <summary>Renders and waits until <paramref name="done"/>; trusts the test container's host key when asked.</summary>
    private static async Task WaitAsync(ShellHarness app, Func<bool> done)
    {
        for (var i = 0; i < 300 && !done(); i++)
        {
            if (app.Shell.Prompt is HostKeyPromptViewModel hostKey) hostKey.TrustCommand.Execute(null);
            ShellHarness.Render();
            await Task.Delay(30, Token);
        }
        ShellHarness.Render();
        Assert.True(done(), "Timed out");
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private Fixture(ShellHarness app, string local)
        {
            App = app;
            Local = local;
        }

        public ShellHarness App { get; }

        public SftpViewModel Sftp => App.Shell.Sftp;

        public string Local { get; }

        public string Folder { get; } = "sd-ui-" + Guid.NewGuid().ToString("N")[..8];

        public static async Task<Fixture> StartAsync(ServerEnvironment environment)
        {
            var key = await RequireContainerAsync();
            var app = await ShellHarness.StartAsync();
            var credential = new VaultCredential(Guid.NewGuid(), CredentialKind.SshKey, "spike", "dev", null, File.ReadAllText(key), null, Now, Now);
            await app.Vault.SaveCredentialAsync(credential);
            var server = new Server(Guid.NewGuid(), "SPIKE-01", "127.0.0.1", environment, ServerOs.Linux, null, false, null, [],
                [new ServerEndpoint(Guid.NewGuid(), EndpointProtocol.Ssh, 2222, credential.Id, null)], Now, Now);
            await app.Store.SaveServerAsync(server);

            var local = Path.Combine(Path.GetTempPath(), "sd-sftp-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(Path.Combine(local, "kaynak", "alt"));
            Directory.CreateDirectory(Path.Combine(local, "hedef"));
            File.WriteAllText(Path.Combine(local, "kaynak", "rapor ğüş.txt"), "merhaba dünya");
            File.WriteAllText(Path.Combine(local, "kaynak", "alt", "derin.txt"), new string('x', 200_000));

            var fixture = new Fixture(app, local);
            app.Shell.OpenSftp(server.Id);
            await WaitAsync(app, () => fixture.Sftp.IsConnected && fixture.Sftp.RemotePath.Length > 0); // the home folder is listed after connecting

            // A fresh remote folder for this test, made through the UI.
            var making = fixture.Sftp.NewRemoteFolderCommand.ExecuteAsync(null);
            var name = Assert.IsType<NamePromptViewModel>(app.Shell.Prompt);
            name.Name = fixture.Folder;
            name.ConfirmCommand.Execute(null);
            await making;
            await fixture.Sftp.OpenAsync(fixture.Sftp.RemoteEntries.Single(e => e.Name == fixture.Folder), remote: true);
            fixture.Sftp.NavigateLocal(Path.Combine(local, "kaynak"));
            return fixture;
        }

        public string LocalPath(params string[] parts) => Path.Combine([Local, .. parts]);

        public async Task UploadAndWaitAsync(params string[] paths)
        {
            await Sftp.UploadPathsAsync(paths);
            await WaitAsync(App, () => Sftp.Transfers.All(t => !t.IsActive));
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (Sftp.IsConnected)
                {
                    await Sftp.NavigateRemoteAsync(Core.Files.RemotePath.Parent(Sftp.RemotePath));
                    if (Sftp.RemoteEntries.FirstOrDefault(e => e.Name == Folder) is { } folder)
                    {
                        var deleting = Sftp.DeleteRemoteCommand.ExecuteAsync(new List<FileRow> { folder });
                        if (App.Shell.Prompt is CriticalConfirmViewModel confirm)
                        {
                            confirm.Typed = confirm.ServerName;
                            confirm.ConfirmCommand.Execute(null);
                        }
                        await deleting;
                    }
                }
            }
            finally
            {
                await App.DisposeAsync();
                Directory.Delete(Local, recursive: true);
            }
        }
    }

    [AvaloniaFact]
    public async Task UploadFolder_VerifiesSha256_SkipsConflict_DownloadsBack()
    {
        await using var f = await Fixture.StartAsync(ServerEnvironment.Development);

        await f.UploadAndWaitAsync(f.LocalPath("kaynak", "rapor ğüş.txt"), f.LocalPath("kaynak", "alt"));

        Assert.Equal(2, f.Sftp.Transfers.Count);
        Assert.All(f.Sftp.Transfers, t => Assert.Equal((TransferState.Done, "✓ SHA-256 doğrulandı"), (t.State, t.StatusText)));
        // The pane refreshes after the queue empties; wait for it rather than for the transfers.
        await WaitAsync(f.App, () => f.Sftp.RemoteEntries.Count == 2);
        Assert.Equal(["alt", "rapor ğüş.txt"], f.Sftp.RemoteEntries.Select(e => e.Name));
        f.App.Snapshot("60-sftp");

        // Same file again: the conflict sheet asks; "Atla" queues nothing.
        var again = f.Sftp.UploadPathsAsync([f.LocalPath("kaynak", "rapor ğüş.txt")]);
        await WaitAsync(f.App, () => f.App.Shell.Prompt is ConflictPromptViewModel);
        var conflict = (ConflictPromptViewModel)f.App.Shell.Prompt!;
        Assert.Equal("rapor ğüş.txt", conflict.Name);
        f.App.Snapshot("61-sftp-conflict");
        conflict.SkipCommand.Execute(null);
        await again;
        Assert.Equal(2, f.Sftp.Transfers.Count);

        // Download the folder into another local folder.
        f.Sftp.NavigateLocal(f.LocalPath("hedef"));
        await f.Sftp.DownloadRowsAsync([f.Sftp.RemoteEntries.Single(e => e.Name == "alt")]);
        await WaitAsync(f.App, () => f.Sftp.Transfers.All(t => !t.IsActive));
        Assert.Equal(File.ReadAllText(f.LocalPath("kaynak", "alt", "derin.txt")), File.ReadAllText(f.LocalPath("hedef", "alt", "derin.txt")));
        Assert.Equal("✓ SHA-256 doğrulandı", f.Sftp.Transfers[^1].StatusText);
        await WaitAsync(f.App, () => f.Sftp.LocalEntries.Any(e => e.Name == "alt" && e.IsDirectory));

        // Delete outside Production: a plain confirmation, no typing.
        var deleting = f.Sftp.DeleteRemoteCommand.ExecuteAsync(new List<FileRow> { f.Sftp.RemoteEntries.Single(e => e.Name == "rapor ğüş.txt") });
        var confirm = Assert.IsType<CriticalConfirmViewModel>(f.App.Shell.Prompt);
        Assert.False(confirm.RequireTyping);
        confirm.ConfirmCommand.Execute(null);
        await deleting;
        Assert.Equal(["alt"], f.Sftp.RemoteEntries.Select(e => e.Name));
    }

    [AvaloniaFact]
    public async Task Production_OverwriteAndDeleteNeedServerName()
    {
        await using var f = await Fixture.StartAsync(ServerEnvironment.Production);
        Assert.True(f.Sftp.IsProduction);
        await f.UploadAndWaitAsync(f.LocalPath("kaynak", "rapor ğüş.txt"));

        File.WriteAllText(f.LocalPath("kaynak", "rapor ğüş.txt"), "yeni içerik");
        var overwrite = f.Sftp.UploadPathsAsync([f.LocalPath("kaynak", "rapor ğüş.txt")]);
        await WaitAsync(f.App, () => f.App.Shell.Prompt is ConflictPromptViewModel);
        ((ConflictPromptViewModel)f.App.Shell.Prompt!).OverwriteCommand.Execute(null);
        await WaitAsync(f.App, () => f.App.Shell.Prompt is CriticalConfirmViewModel);
        var confirm = (CriticalConfirmViewModel)f.App.Shell.Prompt!;
        Assert.True(confirm.RequireTyping);
        Assert.False(confirm.CanConfirm);
        f.App.Snapshot("62-sftp-production-overwrite");
        confirm.Typed = "SPIKE-01";
        confirm.ConfirmCommand.Execute(null);
        await overwrite;
        await WaitAsync(f.App, () => f.Sftp.Transfers.All(t => !t.IsActive));
        Assert.Equal(TransferState.Done, f.Sftp.Transfers[^1].State);
        var size = System.Text.Encoding.UTF8.GetByteCount("yeni içerik");
        await WaitAsync(f.App, () => f.Sftp.RemoteEntries.SingleOrDefault()?.Size == size);

        // Esc on the Production delete confirmation keeps the file.
        var deleting = f.Sftp.DeleteRemoteCommand.ExecuteAsync(new List<FileRow> { f.Sftp.RemoteEntries.Single() });
        Assert.True(Assert.IsType<CriticalConfirmViewModel>(f.App.Shell.Prompt).RequireTyping);
        f.App.Shell.DismissCommand.Execute(null);
        await deleting;
        Assert.Single(f.Sftp.RemoteEntries);
    }

    [AvaloniaFact]
    public async Task NamePrompt_RejectsUnsafeAndTakenNames()
    {
        var prompt = new NamePromptViewModel("Yeni klasör", "Oluştur", "", n => n == "var" ? "Bu adla bir öğe zaten var." : null);

        prompt.Name = "../etc";
        prompt.ConfirmCommand.Execute(null);
        Assert.True(prompt.HasError);
        prompt.Name = "var";
        prompt.ConfirmCommand.Execute(null);
        Assert.Equal("Bu adla bir öğe zaten var.", prompt.Error);
        prompt.Name = " yeni ";
        prompt.ConfirmCommand.Execute(null);
        Assert.Equal("yeni", await prompt.Result);
    }

    [AvaloniaFact]
    public async Task ServerDetail_SftpRowOpensSftpPage()
    {
        await using var app = await ShellHarness.StartAsync(sampleServers: 20);
        var server = app.Store.Snapshot.Servers.First(s => s.Endpoints.Any(e => e.Protocol == EndpointProtocol.Ssh) && s.Endpoints.All(e => e.CredentialId is null));
        app.Shell.OpenDetail(server.Id);
        var detail = Assert.IsType<ServerDetailViewModel>(app.Shell.CurrentContent);

        var opening = detail.OpenEndpointCommand.ExecuteAsync(detail.Connections.Single(e => e.Page == Page.Sftp));
        Assert.Equal(Page.Sftp, app.Shell.CurrentPage);
        Assert.Equal(server.Id, app.Shell.Sftp.SelectedTarget?.Server.Id);
        Assert.IsType<CredentialPromptViewModel>(app.Shell.Prompt); // no profile: asks for a login
        app.Shell.DismissCommand.Execute(null);
        await opening;
        await WaitAsync(app, () => !app.Shell.Sftp.IsConnecting);
        Assert.Equal("Bağlantı iptal edildi", app.Shell.Sftp.StatusText);
        Assert.True(app.Shell.Sftp.CanReconnect);
    }
}
