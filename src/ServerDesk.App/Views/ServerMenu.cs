using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using ServerDesk.App.Presentation;
using ServerDesk.App.ViewModels;
using ServerDesk.Core.Inventory;

namespace ServerDesk.App.Views;

/// <summary>
/// The right-click menu of a server, the same wherever a server is listed (server list, sidebar
/// favorites, Dashboard). Attach with <c>v:ServerMenu.ServerId="{Binding Id}"</c>; the menu is built
/// when it opens, from the server's current endpoints.
/// </summary>
public static class ServerMenu
{
    public static readonly AttachedProperty<Guid> ServerIdProperty =
        AvaloniaProperty.RegisterAttached<Control, Guid>("ServerId", typeof(ServerMenu));

    static ServerMenu() => ServerIdProperty.Changed.AddClassHandler<Control>((control, e) =>
    {
        control.ContextRequested -= OnContextRequested;
        if (e.NewValue is Guid id && id != Guid.Empty) control.ContextRequested += OnContextRequested;
    });

    public static Guid GetServerId(Control control) => control.GetValue(ServerIdProperty);

    public static void SetServerId(Control control, Guid value) => control.SetValue(ServerIdProperty, value);

    private static void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control control || TopLevel.GetTopLevel(control)?.DataContext is not ShellViewModel shell) return;
        if (shell.FindServer(GetServerId(control)) is not { } server) return;
        var menu = new ContextMenu { ItemsSource = Items(shell, server) };
        menu.Open(control);
        e.Handled = true;
    }

    internal static List<Control> Items(ShellViewModel shell, Server server)
    {
        var targets = shell.MenuTargets(server);
        var several = targets.Count > 1;
        var ssh = server.Endpoints.FirstOrDefault(e => e.Protocol == EndpointProtocol.Ssh);
        var items = new List<Control>();

        foreach (var endpoint in server.Endpoints)
        {
            var name = endpoint.Protocol switch
            {
                EndpointProtocol.Ssh => "SSH terminali",
                EndpointProtocol.Rdp => "Uzak masaüstü (RDP)",
                _ => OsText.ProtocolName(endpoint.Protocol),
            };
            var color = endpoint.Protocol switch
            {
                EndpointProtocol.Ssh => MenuColors.Ssh,
                EndpointProtocol.Rdp => MenuColors.Rdp,
                _ => MenuColors.Database,
            };
            items.Add(Item($"{name}  :{endpoint.Port}", OsText.ProtocolIcon(endpoint.Protocol), () => _ = shell.ConnectAsync(server, endpoint), color: color));
        }
        if (ssh is not null)
        {
            items.Add(Item("SFTP", "folder_open", () => shell.OpenSftp(server.Id), color: MenuColors.Sftp));
            items.Add(Item("Docker", "deployed_code", () => shell.OpenDocker(server.Id), color: MenuColors.Docker));
        }
        items.Add(new Separator());
        if (ssh is not null) items.Add(Item("Komut çalıştır…", "terminal", () => shell.OpenCommands(server.Id, run: true), color: MenuColors.Ssh));
        items.Add(Item("Komut geçmişi", "history", () => shell.OpenCommands(server.Id, run: false), color: MenuColors.History));
        items.Add(Item("Sağlığı şimdi denetle", "monitor_heart", () => _ = shell.CheckHealthAsync(server.Id), color: MenuColors.Health));
        items.Add(Item("Adresi kopyala", "content_copy", () => _ = shell.CopyAddressAsync(server.Id), color: MenuColors.Copy));
        items.Add(Item(server.IsFavorite ? "Favorilerden çıkar" : "Favorilere ekle", "star", () => _ = shell.ToggleFavoriteAsync(server.Id), color: MenuColors.Favorite));
        items.Add(new Separator());
        items.Add(Item("Ayrıntılar", "info", () => shell.OpenDetail(server.Id), color: MenuColors.Info));
        items.Add(Item("Düzenle…", "edit", () => shell.OpenEditor(server), color: MenuColors.Edit));
        items.Add(Item("Çoğalt…", "file_copy", () => shell.DuplicateServer(server), color: MenuColors.Duplicate));

        var move = new MenuItem { Header = several ? $"{targets.Count} sunucuyu gruba taşı" : "Gruba taşı", Icon = Icon("drive_file_move", MenuColors.Move) };
        var ids = targets.Select(t => t.Id).ToList();
        move.ItemsSource = shell.GroupChoices()
            .Select(g => (Control)Item(g.Label, null, () => _ = shell.MoveServersAsync(ids, g.Id), enabled: targets.Any(t => t.GroupId != g.Id)))
            .ToList();
        items.Add(move);
        items.Add(new Separator());
        items.Add(Item(several ? $"{targets.Count} sunucuyu sil…" : "Sil…", "delete", () => _ = shell.DeleteServersAsync(targets), color: MenuColors.Delete));
        return items;
    }

    private static MenuItem Item(string header, string? icon, Action action, bool enabled = true, IBrush? color = null)
    {
        var item = new MenuItem { Header = header, Icon = icon is null ? null : Icon(icon, color), IsEnabled = enabled };
        item.Click += (_, _) => action();
        return item;
    }

    // Without a color (group names in the move submenu) the icon takes the secondary label color.
    private static TextBlock Icon(string name, IBrush? color = null)
    {
        var icon = new TextBlock { Text = name, Classes = { "icon" }, FontSize = 15 };
        if (color is null) icon.Classes.Add("secondary");
        else icon.Foreground = color;
        return icon;
    }

    /// <summary>macOS system colors; each reads on both the light and the dark menu.</summary>
    private static class MenuColors
    {
        public static readonly IBrush Ssh = Brush("#34C759");
        public static readonly IBrush Rdp = Brush("#5856D6");
        public static readonly IBrush Database = Brush("#FF9500");
        public static readonly IBrush Sftp = Brush("#30B0C7");
        public static readonly IBrush Docker = Brush("#0A84FF");
        public static readonly IBrush History = Brush("#AF52DE");
        public static readonly IBrush Health = Brush("#FF2D55");
        public static readonly IBrush Favorite = Brush("#FFCC00");
        public static readonly IBrush Info = Brush("#0A84FF");
        public static readonly IBrush Delete = Brush("#FF3B30");
        public static readonly IBrush Edit = Brush("#FF9500");
        public static readonly IBrush Duplicate = Brush("#5856D6");
        public static readonly IBrush Copy = Brush("#00C7BE");
        public static readonly IBrush Move = Brush("#A2845E");

        private static ImmutableSolidColorBrush Brush(string hex) => new(Color.Parse(hex));
    }
}
