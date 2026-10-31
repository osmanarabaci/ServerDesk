using Avalonia.Headless.XUnit;
using ServerDesk.App.ViewModels;
using ServerDesk.Core.Inventory;

namespace ServerDesk.App.Tests;

/// <summary>Workspace save sheet, sidebar list and the last-layout offer (sessions themselves need a real webview).</summary>
public sealed class WorkspaceTests
{
    private static Workspace NewWorkspace(Server server, string name, WorkspaceKind kind = WorkspaceKind.User, Guid? endpointId = null) => new(
        kind == WorkspaceKind.LastLayout ? Workspace.LastLayoutId : Guid.NewGuid(), name, null, kind, false,
        [new WorkspaceItem(server.Id, endpointId ?? server.Endpoints[0].Id, 0, true, null)], DateTimeOffset.Now);

    [AvaloniaFact]
    public async Task Unlock_WithLastLayout_OffersRestoreOncePerLaunch()
    {
        await using var app = await ShellHarness.StartAsync(sampleServers: 5, unlock: false);
        await app.Store.SaveWorkspaceAsync(NewWorkspace(app.Store.Snapshot.Servers[0], "Son çalışma düzeni", WorkspaceKind.LastLayout));

        await app.Vault.CreateAsync("test-parolası-1");
        Assert.Equal("Son çalışma düzeni: 1 oturum", app.Shell.RestoreOffer);
        app.Snapshot("40-restore-offer");

        app.Shell.DismissRestoreOfferCommand.Execute(null);
        app.Vault.Lock();
        await app.Vault.UnlockAsync("test-parolası-1");
        Assert.False(app.Shell.HasRestoreOffer);
    }

    [AvaloniaFact]
    public async Task Unlock_WithoutLastLayout_OffersNothing()
    {
        await using var app = await ShellHarness.StartAsync(sampleServers: 5);
        Assert.False(app.Shell.HasRestoreOffer);
    }

    [AvaloniaFact]
    public async Task RestoreOffer_EndpointGone_SkipsItAndSaysSo()
    {
        await using var app = await ShellHarness.StartAsync(sampleServers: 5, unlock: false);
        await app.Store.SaveWorkspaceAsync(NewWorkspace(app.Store.Snapshot.Servers[0], "x", WorkspaceKind.LastLayout, Guid.NewGuid()));
        await app.Vault.CreateAsync("test-parolası-1");

        await app.Shell.RestoreLastLayoutCommand.ExecuteAsync(null);

        Assert.False(app.Shell.HasRestoreOffer);
        Assert.False(app.Shell.Terminal.HasSessions);
        Assert.Contains("1 atlandı", app.Shell.Toast, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task SaveSheet_RequiresNameAndSavedSessions()
    {
        await using var app = await ShellHarness.StartAsync(sampleServers: 5);

        app.Shell.SaveWorkspaceCommand.Execute(null);
        var sheet = Assert.IsType<WorkspaceSaveViewModel>(app.Shell.ActiveSheet);
        app.Snapshot("41-workspace-save");

        await sheet.SaveCommand.ExecuteAsync(null);
        Assert.Equal("Workspace adı gerekli.", sheet.Error);

        sheet.Name = "Gece nöbeti";
        await sheet.SaveCommand.ExecuteAsync(null);
        Assert.StartsWith("Kaydedilecek", sheet.Error, StringComparison.Ordinal);
        Assert.Empty(app.Store.UserWorkspaces);

        app.Shell.DismissCommand.Execute(null);
        Assert.Null(app.Shell.ActiveSheet);
    }

    [AvaloniaFact]
    public async Task Sidebar_ListsUserWorkspacesOnlyAndDeleteRemoves()
    {
        await using var app = await ShellHarness.StartAsync(sampleServers: 5);
        var server = app.Store.Snapshot.Servers[0];
        await app.Store.SaveWorkspaceAsync(NewWorkspace(server, "Müşteri A bakım"));
        await app.Store.SaveWorkspaceAsync(NewWorkspace(server, "Son çalışma düzeni", WorkspaceKind.LastLayout));

        var item = Assert.Single(app.Shell.Workspaces);
        Assert.Equal("Müşteri A bakım", item.Name);
        Assert.Equal("1 oturum", item.Description);
        app.Snapshot("42-workspace-sidebar");

        await app.Shell.DeleteWorkspaceCommand.ExecuteAsync(item);
        Assert.Empty(app.Shell.Workspaces);
        Assert.NotNull(app.Store.LastLayout);
    }
}
