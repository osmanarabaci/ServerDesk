using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using ServerDesk.App.ViewModels;

namespace ServerDesk.App.Views;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnShortcut, RoutingStrategies.Tunnel);
        DataContextChanged += (_, _) =>
        {
            if (Shell is { } shell) shell.KeyFilePicker = PickKeyFileAsync;
        };
    }

    /// <summary>Reads a private key file chosen by the user (default folder: ~/.ssh).</summary>
    private async Task<string?> PickKeyFileAsync()
    {
        var sshDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        var files = await StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
        {
            Title = "SSH özel anahtarını seçin",
            AllowMultiple = false,
            SuggestedStartLocation = Directory.Exists(sshDir) ? await StorageProvider.TryGetFolderFromPathAsync(new Uri(sshDir)) : null,
        });
        if (files.Count == 0) return null;
        await using var stream = await files[0].OpenReadAsync();
        if (stream.Length > ServerDesk.Infrastructure.Vault.SshKeyInspector.MaxKeyLength)
            throw new IOException("Dosya bir SSH anahtarı için fazla büyük.");
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }

    private ShellViewModel? Shell => DataContext as ShellViewModel;

    /// <summary>The extended title bar has no system drag area under our content: drag from empty header space.</summary>
    private void OnDragAreaPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ReferenceEquals(e.Source, sender) && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            if (e.ClickCount == 2)
                WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            else
                BeginMoveDrag(e);
        }
    }

    /// <summary>Clicking the already highlighted entry (e.g. Sunucular while on a detail page) still navigates.</summary>
    private void OnNavTapped(object? sender, TappedEventArgs e)
    {
        if (Shell is { SelectedNav: { } nav } shell && nav.Page != shell.CurrentPage)
            shell.GoToCommand.Execute(nav.Page);
    }

    private void OnScrimPressed(object? sender, PointerPressedEventArgs e) => Shell?.DismissCommand.Execute(null);

    /// <summary>Design shortcuts: ⌘1–7 pages, ⌘K Quick Connect, ⌘L lock, ⌃⌘S sidebar, ⌘N add, ⌘F search, Esc.</summary>
    private void OnShortcut(object? sender, KeyEventArgs e)
    {
        if (Shell is not { IsLocked: false } shell) return;

        var command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        var mods = e.KeyModifiers;

        if (e.Key == Key.Escape && shell.HasSheet)
        {
            shell.DismissCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (!mods.HasFlag(command)) return;

        if (e.Key == Key.K && mods.HasFlag(KeyModifiers.Shift))
            shell.OpenCredentialsCommand.Execute(null);
        else if (e.Key == Key.S && mods.HasFlag(KeyModifiers.Control) && mods.HasFlag(KeyModifiers.Meta))
            shell.ToggleSidebarCommand.Execute(null);
        else if (e.Key is >= Key.D1 and <= Key.D7)
            shell.GoToCommand.Execute(shell.NavItems[e.Key - Key.D1].Page);
        else if (e.Key == Key.K)
            shell.QuickConnectCommand.Execute(null);
        else if (e.Key == Key.L)
            shell.LockNowCommand.Execute(null);
        else if (e.Key == Key.N)
            shell.AddServerCommand.Execute(null);
        else if (e.Key == Key.F)
            SearchBox.Focus();
        else
            return;
        e.Handled = true;
    }
}
