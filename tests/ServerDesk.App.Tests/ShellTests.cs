using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using ServerDesk.App.ViewModels;
using ServerDesk.Core.Inventory;

namespace ServerDesk.App.Tests;

public sealed class ShellTests
{
    [AvaloniaFact]
    public async Task LockScreen_WithoutVault_OffersCreation()
    {
        await using var app = await ShellHarness.StartAsync(unlock: false);

        Assert.True(app.Shell.IsLocked);
        Assert.True(app.Shell.Lock.IsCreating);
        Assert.True(app.Snapshot("01-lock-create"));
    }

    [AvaloniaFact]
    public async Task LockScreen_CreatesVaultAndUnlocks()
    {
        await using var app = await ShellHarness.StartAsync(unlock: false);
        app.Shell.Lock.Password = "kisa";
        await app.Shell.Lock.SubmitCommand.ExecuteAsync(null);
        Assert.Equal("Ana parola en az 8 karakter olmalı.", app.Shell.Lock.Error);
        app.Snapshot("02-lock-error");

        app.Shell.Lock.Password = "Ana-Parola-123";
        app.Shell.Lock.ConfirmPassword = "Ana-Parola-123";
        await app.Shell.Lock.SubmitCommand.ExecuteAsync(null);

        Assert.False(app.Shell.IsLocked);
        Assert.True(app.Vault.Exists);
        Assert.Equal("", app.Shell.Lock.Password);
    }

    [AvaloniaFact]
    public async Task Servers_With250Samples_ListsAndFilters()
    {
        await using var app = await ShellHarness.StartAsync(sampleServers: 250);
        app.Shell.Go(Page.Servers);

        Assert.Equal(250, app.Shell.Servers.Rows.Count);
        Assert.Equal("250 / 250 sunucu", app.Shell.Servers.CountText);
        app.Snapshot("03-servers-light");

        app.Shell.Query = "prd db";
        Assert.All(app.Shell.Servers.Rows, r => Assert.Contains("DB", r.Name, StringComparison.Ordinal));
        app.Shell.Servers.SelectedEnvironmentFilter = app.Shell.Servers.EnvironmentFilters[1];
        app.Snapshot("04-servers-filtered");

        Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
        app.Shell.Query = "";
        app.Snapshot("05-servers-dark");
        Application.Current.RequestedThemeVariant = ThemeVariant.Light;
    }

    [AvaloniaFact]
    public async Task Detail_And_Editor_Render()
    {
        await using var app = await ShellHarness.StartAsync(sampleServers: 250);
        var server = app.Store.Snapshot.Servers.First(s => s.Endpoints.Count > 1);
        app.Shell.OpenDetail(server.Id);
        Assert.Equal(server.Name, app.Shell.Title);
        app.Snapshot("06-detail");

        app.Shell.OpenEditor(server);
        Assert.True(app.Shell.HasSheet);
        app.Snapshot("07-editor");
    }

    [AvaloniaFact]
    public async Task Editor_SavesNewServerAndRejectsDuplicateName()
    {
        await using var app = await ShellHarness.StartAsync(sampleServers: 10);
        var existing = app.Store.Snapshot.Servers[0].Name;

        app.Shell.OpenEditor(null);
        var editor = app.Shell.Editor!;
        editor.Name = existing.ToLowerInvariant();
        editor.Host = "10.9.9.9";
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Contains("zaten var", editor.Error, StringComparison.Ordinal);
        app.Snapshot("08-editor-error");

        editor.Name = "PRD-NEW-01";
        editor.Environment = editor.EnvironmentOptions.First(o => o.Value == ServerEnvironment.Production);
        editor.Tags = "yeni-etiket, kritik";
        await editor.SaveCommand.ExecuteAsync(null);

        Assert.False(app.Shell.HasSheet);
        var saved = Assert.Single(app.Store.Snapshot.Servers, s => s.Name == "PRD-NEW-01");
        Assert.Equal(2, saved.TagIds.Count);
        Assert.Equal(11, app.Store.Snapshot.Servers.Count);
    }

    [AvaloniaFact]
    public async Task Shell_EmptyInventory_ShowsEmptyState()
    {
        await using var app = await ShellHarness.StartAsync();
        app.Shell.Go(Page.Servers);

        Assert.True(app.Shell.Servers.IsInventoryEmpty);
        app.Snapshot("09-servers-empty");
    }

    [AvaloniaTheory]
    [InlineData(Page.Dashboard, "10-dashboard")]
    [InlineData(Page.Terminal, "11-terminal")]
    [InlineData(Page.Sftp, "12-sftp")]
    [InlineData(Page.Databases, "13-databases")]
    [InlineData(Page.Containers, "14-containers")]
    [InlineData(Page.Commands, "15-commands")]
    public async Task Pages_RenderWithSampleInventory(Page page, string snapshot)
    {
        await using var app = await ShellHarness.StartAsync(sampleServers: 250);
        app.Shell.Go(page);

        Assert.Equal(page, app.Shell.CurrentPage);
        Assert.True(app.Snapshot(snapshot));
    }

    [AvaloniaFact]
    public async Task Databases_ListsRealDatabaseEndpoints()
    {
        await using var app = await ShellHarness.StartAsync(sampleServers: 250);
        var expected = app.Store.Snapshot.Servers.SelectMany(s => s.Endpoints)
            .Count(e => e.Protocol is EndpointProtocol.Mssql or EndpointProtocol.PostgreSql or EndpointProtocol.MySql);

        Assert.True(expected > 0);
        Assert.Equal(expected, app.Shell.Databases.Connections.Count);
    }

    [AvaloniaFact]
    public async Task QuickConnect_SaveToInventory_OpensPrefilledEditorAndSaves()
    {
        await using var app = await ShellHarness.StartAsync();
        app.Shell.QuickConnectCommand.Execute(null);
        var qc = app.Shell.QuickConnectSheet!;
        app.Snapshot("16-quick-connect");

        qc.SaveToInventoryCommand.Execute(null);
        Assert.Equal("Host veya IP girin.", qc.Error);

        qc.Host = "10.20.30.40";
        qc.Protocol = qc.Protocols[1]; // RDP: port follows to 3389
        Assert.Equal("3389", qc.Port);
        qc.SaveToInventoryCommand.Execute(null);

        var editor = Assert.IsType<ServerEditorViewModel>(app.Shell.ActiveSheet);
        Assert.True(editor.IsNew);
        Assert.Equal("10.20.30.40", editor.Host);
        Assert.Equal(EndpointProtocol.Rdp, Assert.Single(editor.Endpoints).Protocol.Value);
        app.Snapshot("17-quick-connect-save");

        editor.Name = "WIN-QC-01";
        await editor.SaveCommand.ExecuteAsync(null);
        var saved = Assert.Single(app.Store.Snapshot.Servers);
        Assert.Equal(ServerOs.Windows, saved.Os);
        Assert.Equal(3389, Assert.Single(saved.Endpoints).Port);
    }
}
