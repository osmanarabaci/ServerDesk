using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using ServerDesk.App.ViewModels;
using ServerDesk.App.Views;
using ServerDesk.Core.Commands;
using ServerDesk.Core.Inventory;
using Page = ServerDesk.App.ViewModels.Page;

namespace ServerDesk.App.Tests;

/// <summary>Server menu, recent connections and jumps from a server to its tools.</summary>
public sealed class NavigationTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Now;

    private static async Task<Server> AddServerAsync(ShellHarness app, string name, ServerEnvironment environment, params EndpointProtocol[] protocols)
    {
        var endpoints = (protocols.Length == 0 ? [EndpointProtocol.Ssh] : protocols)
            .Select(p => new ServerEndpoint(Guid.NewGuid(), p, EndpointDefaults.Port(p), null, null)).ToList();
        var server = new Server(Guid.NewGuid(), name, "10.0.0." + (app.Store.Snapshot.Servers.Count + 1), environment, ServerOs.Linux, null, false,
            null, [], endpoints, Now, Now);
        await app.Store.SaveServerAsync(server);
        return server;
    }

    private static List<string> Headers(IEnumerable<Control> items) =>
        items.Select(i => i is MenuItem m ? m.Header as string ?? "" : "—").ToList();

    [AvaloniaFact]
    public async Task ServerMenu_ListsTheServersTools()
    {
        await using var app = await ShellHarness.StartAsync();
        var linux = await AddServerAsync(app, "WEB-01", ServerEnvironment.Staging, EndpointProtocol.Ssh, EndpointProtocol.PostgreSql);
        var windows = await AddServerAsync(app, "WIN-01", ServerEnvironment.Test, EndpointProtocol.Rdp);
        await app.Store.CreateGroupAsync(null, "Ofis");

        var items = ServerMenu.Items(app.Shell, linux);
        var headers = Headers(items);
        Assert.Equal(["SSH terminali  :22", "PostgreSQL  :5432", "SFTP", "Docker", "—", "Komut çalıştır…", "Komut geçmişi", "Sağlığı şimdi denetle",
            "Adresi kopyala", "Favorilere ekle", "—", "Ayrıntılar", "Düzenle…", "Çoğalt…", "Gruba taşı", "—", "Sil…"], headers);
        var move = (MenuItem)items.Single(i => i is MenuItem { Header: "Gruba taşı" });
        Assert.Equal(["Grupsuz", "Ofis"], Headers(move.ItemsSource!.Cast<Control>()));
        Assert.False(((MenuItem)move.ItemsSource!.Cast<Control>().First()).IsEnabled); // already ungrouped

        var rdp = Headers(ServerMenu.Items(app.Shell, windows));
        Assert.Contains("Uzak masaüstü (RDP)  :3389", rdp);
        Assert.DoesNotContain("SFTP", rdp);
        Assert.DoesNotContain("Komut çalıştır…", rdp);
    }

    [AvaloniaFact]
    public async Task ServerMenu_OnAMultipleSelection_ActsOnAllSelected()
    {
        await using var app = await ShellHarness.StartAsync();
        await AddServerAsync(app, "A", ServerEnvironment.Test);
        await AddServerAsync(app, "B", ServerEnvironment.Test);
        var group = await app.Store.CreateGroupAsync(null, "Ofis");
        app.Shell.Go(Page.Servers);
        app.Shell.Servers.SetSelectedRows(app.Shell.Servers.Rows.ToList());

        var items = ServerMenu.Items(app.Shell, app.Shell.Servers.Rows[0].Server);
        Assert.Contains("2 sunucuyu sil…", Headers(items));
        var move = (MenuItem)items.Single(i => i is MenuItem { Header: "2 sunucuyu gruba taşı" });
        ((MenuItem)move.ItemsSource!.Cast<Control>().Last()).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        for (var i = 0; i < 50 && app.Store.Snapshot.Servers.Any(s => s.GroupId != group.Id); i++)
        {
            ShellHarness.Render();
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        Assert.All(app.Store.Snapshot.Servers, s => Assert.Equal(group.Id, s.GroupId));
    }

    [AvaloniaFact]
    public async Task RecentConnections_OnDashboard_NewestDistinct_WithoutDeletedServers()
    {
        await using var app = await ShellHarness.StartAsync();
        var web = await AddServerAsync(app, "WEB-01", ServerEnvironment.Production, EndpointProtocol.Ssh, EndpointProtocol.PostgreSql);
        var gone = await AddServerAsync(app, "ESKI-01", ServerEnvironment.Test);
        var ssh = web.Endpoints[0];
        var db = web.Endpoints[1];
        Assert.False(app.Shell.Dashboard.HasRecent);

        await app.Recent.RecordAsync(web.Id, ssh.Id, ConnectionKind.Ssh);
        await app.Recent.RecordAsync(gone.Id, gone.Endpoints[0].Id, ConnectionKind.Ssh);
        await app.Recent.RecordAsync(web.Id, db.Id, ConnectionKind.Database);
        await app.Recent.RecordAsync(web.Id, ssh.Id, ConnectionKind.Ssh);
        await app.Recent.RecordAsync(web.Id, ssh.Id, ConnectionKind.Docker);
        await app.Recent.RecordAsync(Guid.Empty, null, ConnectionKind.Ssh); // Quick Connect without saving: not recorded
        await app.Store.DeleteServersAsync([gone.Id]);

        Assert.Equal([("WEB-01", "Docker"), ("WEB-01", "SSH"), ("WEB-01", "PostgreSQL")], app.Shell.Dashboard.Recent.Select(r => (r.Name, r.Kind)));
        app.Shell.Go(Page.Dashboard);
        app.Snapshot("110-dashboard-recent");

        // Survives a restart: a new service over the same database reads it back.
        var reloaded = new Services.RecentConnectionsService(new Infrastructure.Inventory.SqliteRecentConnectionRepository(app.Database));
        await reloaded.LoadAsync();
        Assert.Equal(3, reloaded.Latest(id => app.Store.Find(id) is not null, 10).Count);

        app.Shell.QuickConnectCommand.Execute(null);
        var quick = Assert.IsType<QuickConnectViewModel>(app.Shell.ActiveSheet);
        Assert.Equal(3, quick.Recent.Count);
        app.Snapshot("111-quick-connect-recent");
    }

    [AvaloniaFact]
    public async Task OpenCommands_FiltersHistoryToTheServer()
    {
        await using var app = await ShellHarness.StartAsync();
        var a = await AddServerAsync(app, "A", ServerEnvironment.Test);
        var b = await AddServerAsync(app, "B", ServerEnvironment.Test);
        await app.Commands.ReloadAsync();
        foreach (var (server, command) in new[] { (a, "uptime"), (b, "df -h"), (a, "free -m") })
            await app.Commands.AddHistoryAsync(new CommandHistoryEntry(0, server.Id, server.Name, command, CommandSource.CommandCenter, 0, false, Now));

        app.Shell.OpenCommands(a.Id, run: false);
        Assert.Equal(Page.Commands, app.Shell.CurrentPage);
        Assert.Equal("Sunucu: A", app.Shell.Commands.ServerFilterLabel);
        Assert.Equal(["free -m", "uptime"], app.Shell.Commands.History.Select(h => h.Command));
        app.Snapshot("112-commands-filtered");

        app.Shell.Commands.ClearServerFilterCommand.Execute(null);
        Assert.Equal(3, app.Shell.Commands.History.Count);
    }

    [AvaloniaFact]
    public async Task Detail_OffersDockerAndCommands()
    {
        await using var app = await ShellHarness.StartAsync();
        var server = await AddServerAsync(app, "WEB-01", ServerEnvironment.Staging);
        app.Shell.OpenDetail(server.Id);
        var detail = Assert.IsType<ServerDetailViewModel>(app.Shell.CurrentContent);
        Assert.True(detail.HasSsh);
        Assert.Equal(["SSH Terminal", "SFTP", "Docker"], detail.Connections.Select(c => c.Label));
        app.Snapshot("113-detail-actions");

        detail.RunCommandCommand.Execute(null);
        Assert.Equal(Page.Commands, app.Shell.CurrentPage);
        Assert.Equal(server.Id, Assert.IsType<CommandRunViewModel>(app.Shell.ActiveSheet).Target?.Server.Id);
    }
}
