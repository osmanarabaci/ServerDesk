using Avalonia.Headless.XUnit;
using Avalonia.Input;
using ServerDesk.App.ViewModels;
using ServerDesk.Core.Inventory;
using ServerDesk.Infrastructure.Ssh;
using Page = ServerDesk.App.ViewModels.Page;

namespace ServerDesk.App.Tests;

/// <summary>Keyboard shortcuts through MainWindow.TryShortcut (also the path the terminal forwards keys on).</summary>
public sealed class ShortcutTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Now;
    private static readonly KeyModifiers Command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;

    private static async Task<Server> AddServerAsync(ShellHarness app, string name)
    {
        var server = new Server(Guid.NewGuid(), name, "127.0.0.1", ServerEnvironment.Test, ServerOs.Linux, null, false, null, [],
            [new ServerEndpoint(Guid.NewGuid(), EndpointProtocol.Ssh, 1, null, null)], Now, Now);
        await app.Store.SaveServerAsync(server);
        return server;
    }

    /// <summary>
    /// Rendering the Terminal page creates the terminal's web view; WebView2 needs an STA thread and the
    /// headless test thread is MTA, so these run on macOS (the logic has nothing platform-specific).
    /// </summary>
    private static void SkipOnWindows() =>
        Assert.SkipWhen(OperatingSystem.IsWindows(), "WebView2 cannot start on the headless (MTA) test thread.");

    /// <summary>A tab that never connects: sessions connect only when a terminal surface attaches.</summary>
    private static TerminalSessionViewModel OpenTab(ShellHarness app, Server server, string title)
    {
        var session = new TerminalSessionViewModel(title, server.Environment, true, new SshTarget("127.0.0.1", 1, "dev"), new SshAuth("x", null, null),
            _ => Task.FromResult(false), _ => { })
        {
            ServerId = server.Id,
            EndpointId = server.Endpoints[0].Id,
        };
        app.Shell.Terminal.Open(session);
        return session;
    }

    [AvaloniaFact]
    public async Task CommandSlash_ShowsTheList_EvenAsShiftSeven()
    {
        await using var app = await ShellHarness.StartAsync();
        Assert.True(app.Window.TryShortcut(Key.D7, "/", Command | KeyModifiers.Shift)); // Turkish keyboard
        var sheet = Assert.IsType<ShortcutsViewModel>(app.Shell.ActiveSheet);
        Assert.Contains(sheet.Groups, g => g.Title == "Terminal");
        app.Snapshot("120-shortcuts");
        app.Shell.DismissCommand.Execute(null);
        Assert.Null(app.Shell.ActiveSheet);
    }

    [AvaloniaFact]
    public async Task CommandW_AsksBeforeClosingTheTab()
    {
        SkipOnWindows();
        await using var app = await ShellHarness.StartAsync();
        var server = await AddServerAsync(app, "WEB-01");
        var first = OpenTab(app, server, "WEB-01");
        var second = OpenTab(app, server, "WEB-01 (2)");
        app.Shell.Go(Page.Terminal);

        Assert.True(app.Window.TryShortcut(Key.W, "w", Command));
        var confirm = Assert.IsType<CriticalConfirmViewModel>(app.Shell.ActiveSheet);
        Assert.False(confirm.RequireTyping);
        app.Shell.DismissCommand.Execute(null);
        ShellHarness.Render();
        Assert.Equal(2, app.Shell.Terminal.Sessions.Count);

        app.Window.TryShortcut(Key.W, "w", Command);
        Assert.IsType<CriticalConfirmViewModel>(app.Shell.ActiveSheet).ConfirmCommand.Execute(null);
        ShellHarness.Render();
        Assert.Equal([first], app.Shell.Terminal.Sessions);
        Assert.NotEqual(second, app.Shell.Terminal.Active);
    }

    [AvaloniaFact]
    public async Task CtrlTab_AndBrackets_CycleTabs_CommandD_Splits()
    {
        await using var app = await ShellHarness.StartAsync();
        var server = await AddServerAsync(app, "WEB-01");
        var a = OpenTab(app, server, "A");
        var b = OpenTab(app, server, "B");
        var c = OpenTab(app, server, "C");
        app.Shell.Go(Page.Terminal);
        Assert.Equal(c, app.Shell.Terminal.Active);

        app.Window.TryShortcut(Key.Tab, null, KeyModifiers.Control);
        Assert.Equal(a, app.Shell.Terminal.Active); // wraps around
        app.Window.TryShortcut(Key.Tab, null, KeyModifiers.Control | KeyModifiers.Shift);
        Assert.Equal(c, app.Shell.Terminal.Active);
        app.Window.TryShortcut(Key.OemOpenBrackets, "{", Command | KeyModifiers.Shift);
        Assert.Equal(b, app.Shell.Terminal.Active);

        app.Window.TryShortcut(Key.D, "d", Command);
        Assert.True(app.Shell.Terminal.IsSplit);
    }

    [AvaloniaFact]
    public async Task CommandT_OpensAnotherTabToTheSameServer()
    {
        SkipOnWindows();
        await using var app = await ShellHarness.StartAsync();
        var server = await AddServerAsync(app, "WEB-01");
        OpenTab(app, server, "WEB-01");
        app.Shell.Go(Page.Terminal);

        app.Window.TryShortcut(Key.T, "t", Command);
        // No vault profile on the endpoint: the new tab asks for a login to that server.
        var login = Assert.IsType<CredentialPromptViewModel>(app.Shell.ActiveSheet);
        Assert.Contains("127.0.0.1", login.Address, StringComparison.Ordinal);
        app.Shell.DismissCommand.Execute(null);
        for (var i = 0; i < 50 && app.Shell.HasSheet; i++)
        {
            ShellHarness.Render();
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        Assert.Single(app.Shell.Terminal.Sessions); // cancelled: no second tab

        app.Shell.Go(Page.Dashboard);
        app.Window.TryShortcut(Key.T, "t", Command);
        Assert.IsType<QuickConnectViewModel>(app.Shell.ActiveSheet); // outside the terminal: Quick Connect
    }

    [AvaloniaFact]
    public async Task F2_RenamesTheSelectedGroup_ElseEditsTheServer()
    {
        await using var app = await ShellHarness.StartAsync();
        await app.Store.CreateGroupAsync(null, "Ofis");
        await AddServerAsync(app, "WEB-01");
        app.Shell.SelectedGroup = app.Shell.Groups.Single();

        var renaming = app.Shell.RenameSelectionAsync(groupFocused: true);
        var prompt = Assert.IsType<NamePromptViewModel>(app.Shell.ActiveSheet);
        Assert.Equal("Ofis", prompt.Name);
        app.Shell.DismissCommand.Execute(null);
        await renaming;

        app.Shell.Go(Page.Servers);
        app.Shell.Servers.SetSelectedRows([app.Shell.Servers.Rows.Single()]);
        await app.Shell.RenameSelectionAsync(groupFocused: false);
        Assert.IsType<ServerEditorViewModel>(app.Shell.ActiveSheet);
    }
}
