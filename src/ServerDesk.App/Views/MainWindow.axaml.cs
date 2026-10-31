using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using ServerDesk.App.ViewModels;
using Page = ServerDesk.App.ViewModels.Page;

namespace ServerDesk.App.Views;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnShortcut, RoutingStrategies.Tunnel);
        // Any use of the window postpones the auto-lock (the terminal reports its own keys).
        AddHandler(KeyDownEvent, (_, _) => Shell?.NoteActivity(), RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerMovedEvent, (_, _) => Shell?.NoteActivity(), RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerWheelChangedEvent, (_, _) => Shell?.NoteActivity(), RoutingStrategies.Tunnel, handledEventsToo: true);
        DragDrop.AddDragOverHandler(GroupList, OnGroupDragOver);
        DragDrop.AddDropHandler(GroupList, OnGroupDrop);
        DataContextChanged += (_, _) =>
        {
            if (Shell is not { } shell) return;
            shell.KeyFilePicker = PickKeyFileAsync;
            shell.OpenTextFile = OpenTextFileAsync;
            shell.SaveTextFile = SaveTextFileAsync;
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

    /// <summary>Reads a text file the user picks (CSV or ~/.ssh/config elsewhere); null when cancelled or too large.</summary>
    private async Task<(string Name, string Text)?> OpenTextFileAsync(string title)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions { Title = title, AllowMultiple = false });
        if (files.Count == 0) return null;
        await using var stream = await files[0].OpenReadAsync();
        if (stream.Length > 16 * 1024 * 1024)
        {
            Shell?.ShowToast("Dosya çok büyük (en fazla 16 MB).");
            return null;
        }
        using var reader = new StreamReader(stream);
        return (files[0].TryGetLocalPath() ?? files[0].Name, await reader.ReadToEndAsync());
    }

    private async Task<string?> SaveTextFileAsync(string suggestedName, string text)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new Avalonia.Platform.Storage.FilePickerSaveOptions
        {
            Title = "Kaydet",
            SuggestedFileName = suggestedName,
            DefaultExtension = Path.GetExtension(suggestedName).TrimStart('.'),
        });
        if (file is null) return null;
        await using var stream = await file.OpenWriteAsync();
        stream.SetLength(0);
        await using var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        await writer.WriteAsync(text);
        return file.Name;
    }

    private ShellViewModel? Shell => DataContext as ShellViewModel;

    private static GroupItem? GroupAt(object? source) =>
        (source as Avalonia.Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext as GroupItem;

    /// <summary>Servers dragged from the list can be dropped on a group in the sidebar.</summary>
    private void OnGroupDragOver(object? sender, DragEventArgs e) =>
        e.DragEffects = e.DataTransfer.Contains(ServersView.ServersFormat) && GroupAt(e.Source) is not null ? DragDropEffects.Move : DragDropEffects.None;

    private async void OnGroupDrop(object? sender, DragEventArgs e)
    {
        if (Shell is not { } shell || GroupAt(e.Source) is not { } group || e.DataTransfer.TryGetValue(ServersView.ServersFormat) is not { } ids) return;
        var serverIds = ids.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(id => Guid.TryParse(id, out var g) ? g : Guid.Empty)
            .Where(g => g != Guid.Empty).ToList();
        await shell.MoveServersAsync(serverIds, group.Id);
    }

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

        if (e.Key == Key.Escape && shell.HasSheet)
        {
            shell.DismissCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F2 && e.KeyModifiers == KeyModifiers.None && !shell.HasSheet && shell.CurrentPage != Page.Sftp)
        {
            _ = shell.RenameSelectionAsync(groupFocused: GroupList.IsKeyboardFocusWithin);
            e.Handled = true;
            return;
        }
        if (TryShortcut(e.Key, e.KeySymbol, e.KeyModifiers)) e.Handled = true;
    }

    /// <summary>
    /// The app's shortcuts; also called for keys the terminal (a web view with its own focus)
    /// passes on. Returns whether the key was a shortcut.
    /// </summary>
    public bool TryShortcut(Key key, string? symbol, KeyModifiers mods)
    {
        if (Shell is not { IsLocked: false } shell) return false;
        var command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;

        // Ctrl+Tab cycles terminal tabs on every platform (on macOS Control is not ⌘).
        if (key == Key.Tab && mods.HasFlag(KeyModifiers.Control) && !shell.HasSheet)
        {
            shell.SelectTab(mods.HasFlag(KeyModifiers.Shift) ? -1 : 1);
            return true;
        }
        if (!mods.HasFlag(command)) return false;

        // By the typed character: "/" is Shift+7 on a Turkish keyboard.
        if (symbol == "/")
            _ = shell.ShowShortcutsAsync();
        else if (symbol == "," || key == Key.OemComma)
            _ = shell.OpenSettingsCommand.ExecuteAsync(null);
        else if (shell.HasSheet)
            return false; // the rest acts on the window behind an open sheet
        else if (key == Key.K && mods.HasFlag(KeyModifiers.Shift))
            shell.OpenCredentialsCommand.Execute(null);
        else if (key == Key.S && mods.HasFlag(KeyModifiers.Control) && mods.HasFlag(KeyModifiers.Meta))
            shell.ToggleSidebarCommand.Execute(null);
        else if (key == Key.OemCloseBrackets && mods.HasFlag(KeyModifiers.Shift))
            shell.SelectTab(1);
        else if (key == Key.OemOpenBrackets && mods.HasFlag(KeyModifiers.Shift))
            shell.SelectTab(-1);
        else if (key is >= Key.D1 and <= Key.D7)
            shell.GoToCommand.Execute(shell.NavItems[key - Key.D1].Page);
        else if (key == Key.K)
            shell.QuickConnectCommand.Execute(null);
        else if (key == Key.L)
            shell.LockNowCommand.Execute(null);
        else if (key == Key.N)
            shell.AddServerCommand.Execute(null);
        else if (key == Key.F)
            SearchBox.Focus();
        else if (key == Key.T)
            _ = shell.NewTabAsync();
        else if (key == Key.W)
            _ = shell.CloseActiveTabAsync();
        else if (key == Key.D)
            shell.ToggleSplit();
        else
            return false;
        return true;
    }
}
