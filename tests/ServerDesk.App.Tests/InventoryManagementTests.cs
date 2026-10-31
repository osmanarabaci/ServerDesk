using Avalonia.Headless.XUnit;
using ServerDesk.App.ViewModels;
using ServerDesk.Core.Inventory;

namespace ServerDesk.App.Tests;

/// <summary>Groups, deleting and duplicating servers, renaming and deleting workspaces.</summary>
public sealed class InventoryManagementTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Now;

    private static async Task<Server> AddServerAsync(ShellHarness app, string name, ServerEnvironment environment, Guid? groupId = null)
    {
        var server = new Server(Guid.NewGuid(), name, "10.0.0." + (app.Store.Snapshot.Servers.Count + 1), environment, ServerOs.Linux, groupId, false,
            "not", [], [new ServerEndpoint(Guid.NewGuid(), EndpointProtocol.Ssh, 22, null, null)], Now, Now);
        await app.Store.SaveServerAsync(server);
        return server;
    }

    /// <summary>Answers the name prompt the command opened and waits for the command.</summary>
    private static async Task AnswerNameAsync(ShellHarness app, Task running, string name)
    {
        var prompt = Assert.IsType<NamePromptViewModel>(app.Shell.ActiveSheet);
        prompt.Name = name;
        prompt.ConfirmCommand.Execute(null);
        await running;
    }

    private static GroupItem Group(ShellHarness app, string name) => app.Shell.Groups.Single(g => g.Name == name);

    [AvaloniaFact]
    public async Task Groups_CreateNestRenameAndRejectDuplicateNames()
    {
        await using var app = await ShellHarness.StartAsync();
        Assert.Empty(app.Shell.Groups); // the section still offers + on an empty inventory

        await AnswerNameAsync(app, app.Shell.NewGroupCommand.ExecuteAsync(null), "Müşteri A");
        await AnswerNameAsync(app, app.Shell.NewSubgroupCommand.ExecuteAsync(Group(app, "Müşteri A")), "Prod");
        Assert.Equal(["Müşteri A", "Prod"], app.Shell.Groups.Select(g => g.Name));
        Assert.Equal(app.Store.Snapshot.Groups.Single(g => g.Name == "Müşteri A").Id, app.Store.Snapshot.Groups.Single(g => g.Name == "Prod").ParentId);

        // A sibling with the same name (ignoring case) is refused in the prompt; the sheet stays open.
        var running = app.Shell.NewGroupCommand.ExecuteAsync(null);
        var prompt = Assert.IsType<NamePromptViewModel>(app.Shell.ActiveSheet);
        prompt.Name = "müşteri a";
        prompt.ConfirmCommand.Execute(null);
        Assert.Contains("zaten var", prompt.Error, StringComparison.Ordinal);
        app.Shell.DismissCommand.Execute(null);
        await running;
        Assert.Equal(2, app.Store.Snapshot.Groups.Count);

        await AnswerNameAsync(app, app.Shell.RenameGroupCommand.ExecuteAsync(Group(app, "Prod")), "Production");
        Assert.Contains(app.Shell.Groups, g => g.Name == "Production");
        app.Snapshot("100-groups");
    }

    [AvaloniaFact]
    public async Task DeleteGroup_MovesServersAndSubgroupsUp_DeletesNoServer()
    {
        await using var app = await ShellHarness.StartAsync();
        var top = await app.Store.CreateGroupAsync(null, "Müşteri A");
        var middle = await app.Store.CreateGroupAsync(top.Id, "Prod");
        var leaf = await app.Store.CreateGroupAsync(middle.Id, "Web");
        var inMiddle = await AddServerAsync(app, "PRD-WEB-01", ServerEnvironment.Production, middle.Id);
        var inLeaf = await AddServerAsync(app, "PRD-WEB-02", ServerEnvironment.Production, leaf.Id);

        var running = app.Shell.DeleteGroupCommand.ExecuteAsync(Group(app, "Prod"));
        var confirm = Assert.IsType<CriticalConfirmViewModel>(app.Shell.ActiveSheet);
        Assert.Equal("1 sunucu ve 1 alt grup “Müşteri A” altına taşınacak. Hiçbir sunucu silinmez.", confirm.Lead);
        Assert.True(confirm.CanConfirm); // not a server: no typing
        app.Snapshot("101-group-delete");
        confirm.ConfirmCommand.Execute(null);
        await running;

        Assert.DoesNotContain(app.Store.Snapshot.Groups, g => g.Id == middle.Id);
        Assert.Equal(top.Id, app.Store.Find(inMiddle.Id)!.GroupId);
        Assert.Equal(top.Id, app.Store.Snapshot.Groups.Single(g => g.Id == leaf.Id).ParentId);
        Assert.Equal(leaf.Id, app.Store.Find(inLeaf.Id)!.GroupId);
        Assert.Equal(2, app.Store.Snapshot.Servers.Count);
    }

    [AvaloniaFact]
    public async Task DeleteGroup_SubgroupNameClash_IsRefusedAndChangesNothing()
    {
        await using var app = await ShellHarness.StartAsync();
        var top = await app.Store.CreateGroupAsync(null, "A");
        await app.Store.CreateGroupAsync(null, "Web");
        await app.Store.CreateGroupAsync(top.Id, "Web");
        var server = await AddServerAsync(app, "S1", ServerEnvironment.Test, top.Id);

        await Assert.ThrowsAsync<InventoryConflictException>(() => app.Store.DeleteGroupAsync(top.Id));
        Assert.Equal(3, app.Store.Snapshot.Groups.Count);
        Assert.Equal(top.Id, app.Store.Find(server.Id)!.GroupId);
    }

    [AvaloniaFact]
    public async Task MoveServers_IntoGroup()
    {
        await using var app = await ShellHarness.StartAsync();
        var group = await app.Store.CreateGroupAsync(null, "Ofis");
        var a = await AddServerAsync(app, "A", ServerEnvironment.Test);
        var b = await AddServerAsync(app, "B", ServerEnvironment.Test);

        await app.Shell.MoveServersAsync([a.Id, b.Id], group.Id);
        Assert.All(app.Store.Snapshot.Servers, s => Assert.Equal(group.Id, s.GroupId));
        Assert.Equal(2, Group(app, "Ofis").Count);
        Assert.Equal("2 sunucu → Ofis", app.Shell.Toast);
    }

    [AvaloniaFact]
    public async Task DeleteServer_NonProduction_OneConfirmation_CancelKeepsIt()
    {
        await using var app = await ShellHarness.StartAsync();
        var server = await AddServerAsync(app, "TST-01", ServerEnvironment.Test);
        app.Shell.Go(Page.Servers);

        var running = app.Shell.DeleteServersAsync([server]);
        var confirm = Assert.IsType<CriticalConfirmViewModel>(app.Shell.ActiveSheet);
        Assert.False(confirm.RequireTyping);
        app.Shell.DismissCommand.Execute(null);
        Assert.False(await running);
        Assert.NotNull(app.Store.Find(server.Id));

        running = app.Shell.DeleteServersAsync([server]);
        Assert.IsType<CriticalConfirmViewModel>(app.Shell.ActiveSheet).ConfirmCommand.Execute(null);
        Assert.True(await running);
        Assert.Null(app.Store.Find(server.Id));
        Assert.Equal("TST-01 silindi", app.Shell.Toast);
    }

    [AvaloniaFact]
    public async Task DeleteServers_WithProduction_NeedsTheCountPhrase()
    {
        await using var app = await ShellHarness.StartAsync();
        var prd = await AddServerAsync(app, "PRD-DB-01", ServerEnvironment.Production);
        var tst = await AddServerAsync(app, "TST-DB-01", ServerEnvironment.Test);
        app.Shell.Go(Page.Servers);
        app.Shell.Servers.SetSelectedRows(app.Shell.Servers.Rows.ToList());
        Assert.True(app.Shell.Servers.HasMultipleSelection);
        app.Snapshot("102-servers-multi");

        var running = app.Shell.Servers.DeleteCommand.ExecuteAsync(null);
        var confirm = Assert.IsType<CriticalConfirmViewModel>(app.Shell.ActiveSheet);
        Assert.True(confirm.RequireTyping);
        Assert.Equal("2 sunucuyu sil", confirm.ServerName);
        Assert.Contains("PRD-DB-01", confirm.Command, StringComparison.Ordinal);
        confirm.Typed = "PRD-DB-01";
        Assert.False(confirm.CanConfirm);
        confirm.Typed = "2 sunucuyu sil";
        app.Snapshot("103-servers-delete-production");
        confirm.ConfirmCommand.Execute(null);
        await running;

        Assert.Empty(app.Store.Snapshot.Servers);
        Assert.Equal("2 sunucu silindi", app.Shell.Toast);
        Assert.NotEqual(prd.Id, tst.Id);
    }

    [AvaloniaFact]
    public async Task EditorDelete_OnProduction_AsksForTheName()
    {
        await using var app = await ShellHarness.StartAsync();
        var server = await AddServerAsync(app, "PRD-APP-01", ServerEnvironment.Production);
        app.Shell.OpenEditor(server);
        var editor = Assert.IsType<ServerEditorViewModel>(app.Shell.ActiveSheet);

        var running = editor.DeleteCommand.ExecuteAsync(null);
        var confirm = Assert.IsType<CriticalConfirmViewModel>(app.Shell.ActiveSheet);
        Assert.True(confirm.RequireTyping);
        confirm.Typed = "PRD-APP-01";
        confirm.ConfirmCommand.Execute(null);
        await running;

        Assert.Null(app.Store.Find(server.Id));
        Assert.Null(app.Shell.ActiveSheet);
    }

    [AvaloniaFact]
    public async Task Duplicate_OpensEditorWithCopy_SavingAddsSecondServer()
    {
        await using var app = await ShellHarness.StartAsync();
        var group = await app.Store.CreateGroupAsync(null, "Ofis");
        var tagIds = await app.Store.EnsureTagsAsync(["web", "kritik"]);
        var original = await AddServerAsync(app, "WEB-01", ServerEnvironment.Staging, group.Id);
        await app.Store.SaveServerAsync(original with { TagIds = tagIds, IsFavorite = true });
        app.Shell.Go(Page.Servers);

        app.Shell.Servers.DuplicateCommand.Execute(app.Shell.Servers.Rows.Single());
        var editor = Assert.IsType<ServerEditorViewModel>(app.Shell.ActiveSheet);
        Assert.True(editor.IsNew);
        Assert.Equal("WEB-01-kopya", editor.Name);
        Assert.Equal(group.Id, editor.Group.Id);
        Assert.Equal("web, kritik", editor.Tags);
        Assert.Equal("not", editor.Notes);
        app.Snapshot("104-duplicate");

        editor.Host = "10.0.0.99";
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Equal(2, app.Store.Snapshot.Servers.Count);
        var copy = app.Store.Snapshot.Servers.Single(s => s.Name == "WEB-01-kopya");
        Assert.NotEqual(original.Id, copy.Id);
        Assert.False(copy.IsFavorite);
        Assert.Empty(copy.Endpoints.Select(e => e.Id).Intersect(original.Endpoints.Select(e => e.Id)));

        app.Shell.Servers.DuplicateCommand.Execute(app.Shell.Servers.Rows.First(r => r.Name == "WEB-01"));
        Assert.Equal("WEB-01-kopya-2", Assert.IsType<ServerEditorViewModel>(app.Shell.ActiveSheet).Name);
    }

    [AvaloniaFact]
    public async Task Workspaces_RenameAndDelete()
    {
        await using var app = await ShellHarness.StartAsync();
        foreach (var name in new[] { "Gece nöbeti", "Sabah" })
            await app.Store.SaveWorkspaceAsync(new Workspace(Guid.NewGuid(), name, null, WorkspaceKind.User, false, [], Now));
        ShellHarness.Render();
        var night = app.Shell.Workspaces.Single(w => w.Name == "Gece nöbeti");

        var running = app.Shell.RenameWorkspaceCommand.ExecuteAsync(night);
        var prompt = Assert.IsType<NamePromptViewModel>(app.Shell.ActiveSheet);
        prompt.Name = "sabah";
        prompt.ConfirmCommand.Execute(null);
        Assert.Contains("zaten var", prompt.Error, StringComparison.Ordinal);
        prompt.Name = "Gece";
        prompt.ConfirmCommand.Execute(null);
        await running;
        Assert.Contains(app.Shell.Workspaces, w => w.Name == "Gece");

        await app.Shell.DeleteWorkspaceCommand.ExecuteAsync(app.Shell.Workspaces.Single(w => w.Name == "Gece"));
        Assert.Equal(["Sabah"], app.Shell.Workspaces.Select(w => w.Name));
    }
}
