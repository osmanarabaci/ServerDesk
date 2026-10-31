using Avalonia.Headless.XUnit;
using ServerDesk.App.ViewModels;
using ServerDesk.Core.Vault;

namespace ServerDesk.App.Tests;

public sealed class CredentialTests
{
    private static string Key(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", "keys", name));

    private static async Task<CredentialsViewModel> NewPasswordProfileAsync(ShellHarness app, string label, string password = "s3cr3t-ğ")
    {
        app.Shell.OpenCredentialsCommand.Execute(null);
        var sheet = app.Shell.CredentialsSheet!;
        sheet.NewCommand.Execute(null);
        sheet.Label = label;
        sheet.Username = "admin";
        sheet.Password = password;
        await sheet.SaveCommand.ExecuteAsync(null);
        return sheet;
    }

    [AvaloniaFact]
    public async Task PasswordProfile_IsSavedToVaultAndSurvivesRelock()
    {
        await using var app = await ShellHarness.StartAsync();
        var sheet = await NewPasswordProfileAsync(app, "prod-ad");

        Assert.Equal("", sheet.Error);
        var saved = Assert.Single(app.Vault.Credentials);
        Assert.Equal(CredentialKind.Password, saved.Kind);
        Assert.Equal("prod-ad (parola)", app.Vault.DisplayName(saved));
        Assert.Contains("1 kimlik", app.Shell.VaultText, StringComparison.Ordinal);
        app.Snapshot("20-credentials-password");

        app.Shell.LockNowCommand.Execute(null);
        Assert.Empty(app.Vault.Credentials);
        await app.Vault.UnlockAsync("test-parolası-1");
        Assert.Equal("s3cr3t-ğ", Assert.Single(app.Vault.Credentials).Password);
    }

    [AvaloniaFact]
    public async Task SavingProfiles_KeepsTrustedHostKeys()
    {
        await using var app = await ShellHarness.StartAsync();
        await app.Vault.TrustHostAsync(new KnownHost("10.0.0.5", 22, "ssh-ed25519", "SHA256:x", DateTimeOffset.Now));

        await NewPasswordProfileAsync(app, "prod-ad");

        Assert.Single(app.Vault.KnownHosts);
        Assert.Equal(HostKeyStatus.Trusted, app.Vault.VerifyHostKey("10.0.0.5", 22, "ssh-ed25519", "SHA256:x").Status);
    }

    [AvaloniaFact]
    public async Task KeyProfile_ValidatesPassphraseAndShowsFingerprint()
    {
        await using var app = await ShellHarness.StartAsync();
        app.Shell.OpenCredentialsCommand.Execute(null);
        var sheet = app.Shell.CredentialsSheet!;
        sheet.Label = "prod-ops";
        sheet.Kind = sheet.Kinds[1];
        sheet.PrivateKey = Key("test_ed25519_pp");

        await sheet.SaveCommand.ExecuteAsync(null);
        Assert.Contains("passphrase", sheet.Error, StringComparison.Ordinal);
        Assert.Empty(app.Vault.Credentials);

        sheet.Passphrase = "test-pp";
        Assert.Equal("ed25519 · SHA256:7+CoeGSYV1c121mcvVr75ZGn7hGpSm7CPIBbKh03gTQ", sheet.KeyInfo);
        app.Snapshot("21-credentials-key");
        await sheet.SaveCommand.ExecuteAsync(null);

        var saved = Assert.Single(app.Vault.Credentials);
        Assert.Equal(CredentialKind.SshKey, saved.Kind);
        Assert.Equal("test-pp", saved.Passphrase);
        Assert.Equal("prod-ops (ed25519)", app.Vault.DisplayName(saved));
    }

    [AvaloniaFact]
    public async Task Profiles_RejectDuplicateNameAndEmptyPassword()
    {
        await using var app = await ShellHarness.StartAsync();
        var sheet = await NewPasswordProfileAsync(app, "lab-ad");

        sheet.NewCommand.Execute(null);
        sheet.Label = "LAB-AD";
        sheet.Password = "x";
        await sheet.SaveCommand.ExecuteAsync(null);
        Assert.Contains("zaten var", sheet.Error, StringComparison.Ordinal);

        sheet.Label = "lab-2";
        sheet.Password = "";
        await sheet.SaveCommand.ExecuteAsync(null);
        Assert.Equal("Parola gerekli.", sheet.Error);
        Assert.Single(app.Vault.Credentials);
    }

    [AvaloniaFact]
    public async Task Endpoint_AssignedInEditor_ShowsProfileAndDeleteUnassignsAfterWarning()
    {
        await using var app = await ShellHarness.StartAsync(sampleServers: 20);
        await NewPasswordProfileAsync(app, "prod-ad");
        var credential = Assert.Single(app.Vault.Credentials);
        app.Shell.DismissCommand.Execute(null);

        var server = app.Store.Snapshot.Servers[0];
        app.Shell.OpenEditor(server);
        var editor = app.Shell.Editor!;
        var row = editor.Endpoints[0];
        row.Credential = row.Credentials.Single(c => c.Id == credential.Id);
        app.Snapshot("22-editor-credential");
        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Equal(credential.Id, app.Store.Find(server.Id)!.Endpoints[0].CredentialId);
        app.Shell.Go(Page.Servers);
        app.Shell.Servers.Select(server.Id);
        Assert.Contains(app.Shell.Servers.SelectedRow!.Info, i => i.Key == "Kimlik profili" && i.Value == "prod-ad (parola)");

        app.Shell.OpenCredentialsCommand.Execute(null);
        var sheet = app.Shell.CredentialsSheet!;
        Assert.Equal("1 bağlantıda", sheet.Items[0].UsageText);
        await sheet.DeleteCommand.ExecuteAsync(null);
        Assert.True(sheet.IsConfirmingDelete);
        Assert.Contains("1 bağlantıda kullanılıyor", sheet.DeleteWarning, StringComparison.Ordinal);
        Assert.Single(app.Vault.Credentials);

        await sheet.DeleteCommand.ExecuteAsync(null);
        Assert.Empty(app.Vault.Credentials);
        Assert.Null(app.Store.Find(server.Id)!.Endpoints[0].CredentialId);
    }

    [AvaloniaFact]
    public async Task QuickConnect_ProfileFillsUserAndIsSavedOnEndpoint()
    {
        await using var app = await ShellHarness.StartAsync();
        await NewPasswordProfileAsync(app, "shared-dev");
        app.Shell.QuickConnectCommand.Execute(null);
        var qc = app.Shell.QuickConnectSheet!;

        qc.Profile = qc.Profiles[0];
        Assert.Equal("admin", qc.User);
        qc.Host = "10.0.0.5";
        qc.SaveToInventoryCommand.Execute(null);
        var editor = app.Shell.Editor!;
        Assert.Equal(app.Vault.Credentials[0].Id, editor.Endpoints[0].Credential.Id);
    }

    [AvaloniaFact]
    public async Task StoredKey_StaysHiddenUntilRevealed()
    {
        await using var app = await ShellHarness.StartAsync();
        app.Shell.OpenCredentialsCommand.Execute(null);
        var sheet = app.Shell.CredentialsSheet!;
        sheet.Label = "deploy";
        sheet.Kind = sheet.Kinds[1];
        sheet.PrivateKey = Key("test_ed25519");
        Assert.True(sheet.ShowKeyText);
        await sheet.SaveCommand.ExecuteAsync(null);

        Assert.False(sheet.ShowKeyText);
        Assert.StartsWith("ed25519 · SHA256:", sheet.KeyInfo, StringComparison.Ordinal);
        app.Snapshot("23-credentials-key-hidden");

        sheet.ToggleRevealCommand.Execute(null);
        Assert.True(sheet.ShowKeyText);
    }
}
