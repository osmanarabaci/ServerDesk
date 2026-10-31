using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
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
            items.Add(Item($"{name}  :{endpoint.Port}", OsText.ProtocolIcon(endpoint.Protocol), () => _ = shell.ConnectAsync(server, endpoint)));
        }
        if (ssh is not null)
        {
            items.Add(Item("SFTP", "folder_open", () => shell.OpenSftp(server.Id)));
            items.Add(Item("Docker", "deployed_code", () => shell.OpenDocker(server.Id)));
        }
        items.Add(new Separator());
        if (ssh is not null) items.Add(Item("Komut çalıştır…", "terminal", () => shell.OpenCommands(server.Id, run: true)));
        items.Add(Item("Komut geçmişi", "history", () => shell.OpenCommands(server.Id, run: false)));
        items.Add(Item("Sağlığı şimdi denetle", "monitor_heart", () => _ = shell.CheckHealthAsync(server.Id)));
        items.Add(Item("Adresi kopyala", "content_copy", () => _ = shell.CopyAddressAsync(server.Id)));
        items.Add(Item(server.IsFavorite ? "Favorilerden çıkar" : "Favorilere ekle", "star", () => _ = shell.ToggleFavoriteAsync(server.Id)));
        items.Add(new Separator());
        items.Add(Item("Ayrıntılar", "info", () => shell.OpenDetail(server.Id)));
        items.Add(Item("Düzenle…", "edit", () => shell.OpenEditor(server)));
        items.Add(Item("Çoğalt…", "file_copy", () => shell.DuplicateServer(server)));

        var move = new MenuItem { Header = several ? $"{targets.Count} sunucuyu gruba taşı" : "Gruba taşı", Icon = Icon("drive_file_move") };
        var ids = targets.Select(t => t.Id).ToList();
        move.ItemsSource = shell.GroupChoices()
            .Select(g => (Control)Item(g.Label, null, () => _ = shell.MoveServersAsync(ids, g.Id), enabled: targets.Any(t => t.GroupId != g.Id)))
            .ToList();
        items.Add(move);
        items.Add(new Separator());
        items.Add(Item(several ? $"{targets.Count} sunucuyu sil…" : "Sil…", "delete", () => _ = shell.DeleteServersAsync(targets)));
        return items;
    }

    private static MenuItem Item(string header, string? icon, Action action, bool enabled = true)
    {
        var item = new MenuItem { Header = header, Icon = icon is null ? null : Icon(icon), IsEnabled = enabled };
        item.Click += (_, _) => action();
        return item;
    }

    private static TextBlock Icon(string name) => new() { Text = name, Classes = { "icon", "secondary" }, FontSize = 15 };
}
