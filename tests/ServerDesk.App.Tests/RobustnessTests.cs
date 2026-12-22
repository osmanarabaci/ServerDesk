using Avalonia.Headless.XUnit;
using ServerDesk.App.Services;
using ServerDesk.App.ViewModels;
using ServerDesk.Core;
using ServerDesk.Core.Inventory;
using ServerDesk.Core.Vault;
using ServerDesk.Infrastructure.Ssh;

namespace ServerDesk.App.Tests;

/// <summary>Concurrent questions, saves and instances; damaged files; failures outside the expected ones.</summary>
public sealed class RobustnessTests
{
    private static async Task WaitAsync(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++)
        {
            ShellHarness.Render();
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Assert.True(done());
    }

    [AvaloniaFact]
    public async Task HostKeys_AskedAtTheSameTime_AllGetTheirOwnAnswer()
    {
        await using var app = await ShellHarness.StartAsync();
        var first = ((ISshHost)app.Shell).VerifyHostKeyAsync(new SshHostKey("10.0.0.1", 22, "ssh-ed25519", "SHA256:bir"));
        var same = ((ISshHost)app.Shell).VerifyHostKeyAsync(new SshHostKey("10.0.0.1", 22, "ssh-ed25519", "SHA256:bir"));
        var second = ((ISshHost)app.Shell).VerifyHostKeyAsync(new SshHostKey("10.0.0.2", 22, "ssh-ed25519", "SHA256:iki"));
        await WaitAsync(() => app.Shell.Prompt is HostKeyPromptViewModel);

        // The question on screen is not swapped for the later one.
        var shown = Assert.IsType<HostKeyPromptViewModel>(app.Shell.Prompt);
        Assert.Equal("10.0.0.1", shown.Host);
        shown.TrustCommand.Execute(null);
        await WaitAsync(() => app.Shell.Prompt is HostKeyPromptViewModel { Host: "10.0.0.2" });
        ((HostKeyPromptViewModel)app.Shell.Prompt!).RejectCommand.Execute(null);

        await WaitAsync(() => first.IsCompleted && same.IsCompleted && second.IsCompleted);
        Assert.True(await first);
        Assert.True(await same);
        Assert.False(await second);
        Assert.Null(app.Shell.Prompt);
        Assert.Equal("10.0.0.1", Assert.Single(app.Vault.KnownHosts).Host);
    }

    [AvaloniaFact]
    public async Task Lock_RejectsEveryOpenQuestion()
    {
        await using var app = await ShellHarness.StartAsync();
        var first = ((ISshHost)app.Shell).VerifyHostKeyAsync(new SshHostKey("10.0.0.1", 22, "ssh-ed25519", "SHA256:bir"));
        var second = ((ISshHost)app.Shell).VerifyHostKeyAsync(new SshHostKey("10.0.0.2", 22, "ssh-ed25519", "SHA256:iki"));
        await WaitAsync(() => app.Shell.Prompt is not null);

        app.Vault.Lock();
        await WaitAsync(() => first.IsCompleted && second.IsCompleted);

        Assert.False(await first);
        Assert.False(await second);
        Assert.Null(app.Shell.Prompt);
        // Nothing can be checked while locked, so nothing is asked over the lock screen either.
        Assert.False(await ((ISshHost)app.Shell).VerifyHostKeyAsync(new SshHostKey("10.0.0.3", 22, "ssh-ed25519", "SHA256:üç")));
        Assert.Null(app.Shell.Prompt);
    }

    [AvaloniaFact]
    public async Task Vault_SavesAtTheSameTime_KeepEveryChange()
    {
        await using var app = await ShellHarness.StartAsync();
        var now = DateTimeOffset.Now;

        await Task.WhenAll(Enumerable.Range(0, 10).SelectMany(i => new[]
        {
            app.Vault.SaveCredentialAsync(new VaultCredential(Guid.NewGuid(), CredentialKind.Password, $"p{i}", "u", "x", null, null, now, now)),
            app.Vault.TrustHostAsync(new KnownHost($"10.0.0.{i}", 22, "ssh-ed25519", "SHA256:x", now)),
        }));

        Assert.Equal(10, app.Vault.CredentialCount);
        Assert.Equal(10, app.Vault.KnownHosts.Count);
    }

    [AvaloniaFact]
    public async Task LockScreen_DamagedVault_OffersThePreviousSave()
    {
        await using var app = await ShellHarness.StartAsync();
        var now = DateTimeOffset.Now;
        await app.Vault.SaveCredentialAsync(new VaultCredential(Guid.NewGuid(), CredentialKind.Password, "ilk", "u", "x", null, null, now, now));
        await app.Vault.SaveCredentialAsync(new VaultCredential(Guid.NewGuid(), CredentialKind.Password, "ikinci", "u", "x", null, null, now, now));
        app.Vault.Lock();
        var bytes = await File.ReadAllBytesAsync(app.Vault.Path, TestContext.Current.CancellationToken);
        bytes[^20] ^= 0xFF;
        await File.WriteAllBytesAsync(app.Vault.Path, bytes, TestContext.Current.CancellationToken);

        app.Shell.Lock.Password = "test-parolası-1";
        await app.Shell.Lock.SubmitCommand.ExecuteAsync(null);
        Assert.True(app.Shell.Lock.CanRestoreBackup);
        Assert.True(app.Shell.IsLocked);
        app.Snapshot("70-lock-restore-backup");
        await app.Shell.Lock.SubmitCommand.ExecuteAsync(null); // Enter once more: the offer stays
        Assert.True(app.Shell.Lock.CanRestoreBackup);

        await app.Shell.Lock.RestoreBackupCommand.ExecuteAsync(null);

        Assert.False(app.Shell.IsLocked);
        Assert.False(app.Shell.Lock.CanRestoreBackup);
        Assert.Equal("ilk", Assert.Single(app.Vault.Credentials).Label);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LockScreen_OverwrittenVault_OffersTheBackupButANewerFormatDoesNot(bool overwritten)
    {
        await using var app = await ShellHarness.StartAsync();
        var now = DateTimeOffset.Now;
        await app.Vault.SaveCredentialAsync(new VaultCredential(Guid.NewGuid(), CredentialKind.Password, "ilk", "u", "x", null, null, now, now));
        app.Vault.Lock();
        var bytes = await File.ReadAllBytesAsync(app.Vault.Path, TestContext.Current.CancellationToken);
        if (overwritten) Array.Clear(bytes);
        else bytes[8] = 99; // format version
        await File.WriteAllBytesAsync(app.Vault.Path, bytes, TestContext.Current.CancellationToken);

        app.Shell.Lock.Password = "test-parolası-1";
        await app.Shell.Lock.SubmitCommand.ExecuteAsync(null);

        Assert.Equal(overwritten, app.Shell.Lock.CanRestoreBackup);
        Assert.True(app.Shell.Lock.HasError);
    }

    [AvaloniaFact]
    public void StartupMessage_ShowsTitleAndReason()
    {
        var window = new ServerDesk.App.Views.StartupMessageWindow("ServerDesk zaten açık",
            "Kasanın ve envanterin korunması için aynı anda tek ServerDesk çalışır. Açık olan pencereyi kullanın.");
        window.Show();
        ShellHarness.Render();
        using var frame = Avalonia.Headless.HeadlessWindowExtensions.CaptureRenderedFrame(window);
        Assert.NotNull(frame);
        if (Environment.GetEnvironmentVariable("SERVERDESK_SNAPSHOTS") is { Length: > 0 } dir)
        {
            Directory.CreateDirectory(dir);
            frame.Save(Path.Combine(dir, "71-startup-message.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
        }
        window.Close();
    }

    [AvaloniaFact]
    public async Task Vault_OnlyBackupLeft_IsOpenedInsteadOfCreatingANewOne()
    {
        await using var app = await ShellHarness.StartAsync();
        var now = DateTimeOffset.Now;
        await app.Vault.SaveCredentialAsync(new VaultCredential(Guid.NewGuid(), CredentialKind.Password, "ilk", "u", "x", null, null, now, now));
        await app.Vault.SaveCredentialAsync(new VaultCredential(Guid.NewGuid(), CredentialKind.Password, "ikinci", "u", "x", null, null, now, now));
        app.Vault.Lock();
        File.Delete(app.Vault.Path);

        Assert.False(new LockViewModel(app.Vault).IsCreating);
        await app.Vault.UnlockAsync("test-parolası-1");

        Assert.Equal("ilk", Assert.Single(app.Vault.Credentials).Label);
    }

    [AvaloniaFact]
    public async Task HealthScan_OneBadAddress_DoesNotEndTheScan()
    {
        await using var app = await ShellHarness.StartAsync();
        var now = DateTimeOffset.Now;
        foreach (var (name, host) in new[] { ("bozuk", "\0"), ("yerel", "127.0.0.1") })
            await app.Store.SaveServerAsync(new Server(Guid.NewGuid(), name, host, ServerEnvironment.Test, ServerOs.Linux, null, false, null, [],
                [new ServerEndpoint(Guid.NewGuid(), EndpointProtocol.Ssh, 1, null, null)], now, now));

        await app.Health.ScanAllAsync();

        Assert.All(app.Store.Snapshot.Servers, s => Assert.NotNull(app.Health.Latest(s.Id)));
    }

    [Fact]
    public void InstanceLock_SecondInstanceIsRefusedUntilTheFirstEnds()
    {
        var root = Path.Combine(Path.GetTempPath(), "serverdesk-lock-" + Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        try
        {
            using (var first = InstanceLock.TryAcquire(paths, TimeSpan.Zero))
            {
                Assert.NotNull(first);
                Assert.Null(InstanceLock.TryAcquire(paths, TimeSpan.Zero));
            }
            using var next = InstanceLock.TryAcquire(paths, TimeSpan.Zero);
            Assert.NotNull(next);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("Kenar çubuğunu gizle (⌃⌘S)", "Kenar çubuğunu gizle (Ctrl+Alt+S)")]
    [InlineData("Kimlik profilleri (⌘⇧K)", "Kimlik profilleri (Ctrl+Shift+K)")]
    [InlineData("Hazır · ⌘↵ ile çalıştırın", "Hazır · Ctrl+Enter ile çalıştırın")]
    [InlineData("Sunucuyu sil (⌫)", "Sunucuyu sil (Delete)")]
    public void KeyHint_ShowsThisPlatformsKeys(string text, string windows)
    {
        Assert.Equal(text, ServerDesk.App.Views.KeyHint.Localize(text, mac: true));
        Assert.Equal(windows, ServerDesk.App.Views.KeyHint.Localize(text, mac: false));
    }

    [AvaloniaFact]
    public async Task IconButtons_AreNamedForScreenReaders()
    {
        await using var app = await ShellHarness.StartAsync();
        ShellHarness.Render();
        var icons = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(app.Window).OfType<Avalonia.Controls.Button>()
            .Where(b => b.Classes.Contains("icon") && b.IsEffectivelyVisible).ToList();
        Assert.NotEmpty(icons);
        Assert.All(icons, b => Assert.False(string.IsNullOrWhiteSpace(Avalonia.Automation.AutomationProperties.GetName(b))));
    }

    [AvaloniaFact]
    public async Task HostKeys_TwoKeysOfOneServer_SecondIsAskedAgainAsChanged()
    {
        await using var app = await ShellHarness.StartAsync();
        var first = ((ISshHost)app.Shell).VerifyHostKeyAsync(new SshHostKey("10.0.0.1", 22, "ssh-ed25519", "SHA256:bir"));
        var second = ((ISshHost)app.Shell).VerifyHostKeyAsync(new SshHostKey("10.0.0.1", 22, "ssh-ed25519", "SHA256:iki"));
        await WaitAsync(() => app.Shell.Prompt is HostKeyPromptViewModel { Fingerprint: "SHA256:bir" });
        ((HostKeyPromptViewModel)app.Shell.Prompt!).TrustCommand.Execute(null);
        await WaitAsync(() => app.Shell.Prompt is HostKeyPromptViewModel { Fingerprint: "SHA256:iki" } && first.IsCompleted);

        ((HostKeyPromptViewModel)app.Shell.Prompt!).TrustCommand.Execute(null); // whatever the outdated text said
        await WaitAsync(() => app.Shell.Prompt is HostKeyPromptViewModel { Fingerprint: "SHA256:iki", IsChanged: true });
        Assert.False(second.IsCompleted);
        ((HostKeyPromptViewModel)app.Shell.Prompt!).RejectCommand.Execute(null);

        Assert.True(await first);
        Assert.False(await second);
        Assert.Equal("SHA256:bir", Assert.Single(app.Vault.KnownHosts).Fingerprint);
    }

    [AvaloniaFact]
    public async Task HostKey_CannotBeTrustedTheMomentItAppears()
    {
        await using var app = await ShellHarness.StartAsync();
        var check = ((ISshHost)app.Shell).VerifyHostKeyAsync(new SshHostKey("10.0.0.1", 22, "ssh-ed25519", "SHA256:bir"));
        await WaitAsync(() => app.Shell.Prompt is HostKeyPromptViewModel);
        var prompt = (HostKeyPromptViewModel)app.Shell.Prompt!;

        Assert.False(prompt.TrustCommand.CanExecute(null));
        Assert.True(prompt.RejectCommand.CanExecute(null));
        await WaitAsync(() => prompt.TrustCommand.CanExecute(null));

        prompt.TrustCommand.Execute(null);
        await WaitAsync(() => check.IsCompleted);
        Assert.True(await check);
    }
}
