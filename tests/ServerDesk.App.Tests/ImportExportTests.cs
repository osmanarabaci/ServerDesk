using Avalonia.Headless.XUnit;
using ServerDesk.App.ViewModels;
using ServerDesk.Core.Inventory;
using ServerDesk.Core.Vault;

namespace ServerDesk.App.Tests;

/// <summary>Import preview and export; never touches the real ~/.ssh/config.</summary>
public sealed class ImportExportTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Now;

    private const string Config = """
        Host prd-web-01
            HostName 10.0.1.10
            User deploy
        Host stg-db
            HostName 10.0.2.20
            Port 2222
            User postgres
        Host bastion
            HostName 10.0.0.1
        """;

    [AvaloniaFact]
    public async Task SshConfig_Preview_MatchesProfiles_SkipsExisting_ImportsTicked()
    {
        await using var app = await ShellHarness.StartAsync();
        await app.Vault.SaveCredentialAsync(new VaultCredential(Guid.NewGuid(), CredentialKind.Password, "Deploy", "deploy", "x", null, null, Now, Now));
        var bastion = new Server(Guid.NewGuid(), "BASTION", "10.9.9.9", ServerEnvironment.Unspecified, ServerOs.Linux, null, true, "eski not", [],
            [new ServerEndpoint(Guid.NewGuid(), EndpointProtocol.Ssh, 22, null, null)], Now, Now);
        await app.Store.SaveServerAsync(bastion);
        var office = await app.Store.CreateGroupAsync(null, "Ofis");

        var previewing = app.Shell.PreviewImportAsync("SSH config'ten içe aktar", "~/.ssh/config", SshConfigParser.Parse(Config), sourceGroups: false);
        var sheet = Assert.IsType<ImportViewModel>(app.Shell.ActiveSheet);
        Assert.Equal(["prd-web-01", "stg-db", "bastion"], sheet.Rows.Select(r => r.Name));
        Assert.Equal("Profil: Deploy (parola)", sheet.Rows[0].Profile);
        Assert.Equal("postgres: bağlanırken sorulur", sheet.Rows[1].Profile);
        Assert.Equal(["Yeni", "Yeni", "Var · atlanacak"], sheet.Rows.Select(r => r.Status));
        Assert.Equal("2 yeni sunucu", sheet.Summary);
        app.Snapshot("140-import-preview");

        sheet.Rows[1].IsSelected = false;
        Assert.Equal(1, sheet.Count);
        sheet.Group = sheet.Groups.Single(g => g.Id == office.Id);
        await sheet.ImportCommand.ExecuteAsync(null);
        await previewing;

        var web = app.Store.Snapshot.Servers.Single(s => s.Name == "prd-web-01");
        Assert.Equal(("10.0.1.10", ServerEnvironment.Production, office.Id), (web.Host, web.Environment, web.GroupId));
        Assert.Equal(app.Vault.Credentials.Single().Id, web.Endpoints.Single().CredentialId);
        Assert.DoesNotContain(app.Store.Snapshot.Servers, s => s.Name == "stg-db"); // unticked
        Assert.Equal("10.9.9.9", app.Store.Find(bastion.Id)!.Host); // existing, not updated
        Assert.Equal("1 sunucu eklendi, 1 atlandı", app.Shell.Toast);
    }

    [AvaloniaFact]
    public async Task Csv_UpdateExisting_KeepsIdFavoriteAndProfile_CreatesGroups()
    {
        await using var app = await ShellHarness.StartAsync();
        var profile = Guid.NewGuid();
        var existing = new Server(Guid.NewGuid(), "PRD-WEB-01", "10.9.9.9", ServerEnvironment.Production, ServerOs.Linux, null, true, null, [],
            [new ServerEndpoint(Guid.NewGuid(), EndpointProtocol.Ssh, 22, profile, null), new ServerEndpoint(Guid.NewGuid(), EndpointProtocol.MySql, 3306, null, null)],
            Now, Now);
        await app.Store.SaveServerAsync(existing);

        var previewing = app.Shell.PreviewImportAsync("CSV'den içe aktar", "liste.csv", ServerCsv.Parse(ServerCsv.Template), sourceGroups: true);
        var sheet = Assert.IsType<ImportViewModel>(app.Shell.ActiveSheet);
        Assert.True(sheet.HasExisting);
        sheet.UpdateExisting = true;
        Assert.Equal("Var · güncellenecek", sheet.Rows[0].Status);
        Assert.Equal("1 yeni, 1 güncelleme", sheet.Summary);
        await sheet.ImportCommand.ExecuteAsync(null);
        await previewing;

        var updated = app.Store.Find(existing.Id)!;
        Assert.Equal("10.0.1.10", updated.Host);
        Assert.True(updated.IsFavorite);
        Assert.Equal("Müşteri A › Prod", app.Store.Search.GroupPath(updated.GroupId));
        var ssh = updated.Endpoints.Single(e => e.Protocol == EndpointProtocol.Ssh);
        Assert.Equal((existing.Endpoints[0].Id, profile), (ssh.Id, ssh.CredentialId));
        Assert.Contains(updated.Endpoints, e => e.Protocol == EndpointProtocol.MySql); // not in the file: kept
        Assert.Equal(["Müşteri A", "Prod", "Test"], app.Store.Snapshot.Groups.Select(g => g.Name).Order());
        Assert.Equal("1 sunucu eklendi, 1 güncellendi", app.Shell.Toast);
    }

    [AvaloniaFact]
    public async Task Csv_ImportAndExport_ThroughTheWindowsFileDialogs()
    {
        await using var app = await ShellHarness.StartAsync();
        app.Shell.OpenTextFile = _ => Task.FromResult<(string, string)?>(("liste.csv", "name,host\nweb,10.0.0.1\n,eksik\n"));
        var importing = app.Shell.ImportCsvCommand.ExecuteAsync(null);
        var sheet = Assert.IsType<ImportViewModel>(app.Shell.ActiveSheet);
        Assert.Equal(["Satır 3: Ad ve host gerekli."], sheet.Problems);
        app.Snapshot("141-import-problems");
        await sheet.ImportCommand.ExecuteAsync(null);
        await importing;

        string? saved = null;
        app.Shell.SaveTextFile = (name, text) =>
        {
            saved = text;
            return Task.FromResult<string?>("/tmp/" + name);
        };
        await app.Shell.ExportCsvCommand.ExecuteAsync(null);
        Assert.NotNull(saved);
        Assert.StartsWith("﻿name,host,environment", saved, StringComparison.Ordinal);
        Assert.Contains("web,10.0.0.1,,linux,,,22", saved, StringComparison.Ordinal);
        Assert.StartsWith("1 sunucu dışa aktarıldı", app.Shell.Toast, StringComparison.Ordinal);
    }
}
