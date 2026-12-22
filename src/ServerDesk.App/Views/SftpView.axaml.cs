using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using ServerDesk.App.ViewModels;

namespace ServerDesk.App.Views;

/// <summary>
/// Double click opens folders; rows can be dragged to the other pane, and files from Finder or
/// Explorer can be dropped on the server pane to upload them.
/// </summary>
public sealed partial class SftpView : UserControl
{
    // Which pane a drag started in; only this app reads it.
    private static readonly DataFormat<string> PaneFormat = DataFormat.CreateStringApplicationFormat("serverdesk-sftp-pane");

    // DoDragDropAsync needs the press event; the drag starts once the pointer has moved a little.
    private PointerPressedEventArgs? _press;
    private Point _pressAt;
    private ListBox? _pressList;

    public SftpView()
    {
        InitializeComponent();
        foreach (var list in new[] { LocalList, RemoteList })
        {
            list.DoubleTapped += OnDoubleTapped;
            list.AddHandler(PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel);
            list.AddHandler(PointerMovedEvent, OnPointerMoved, RoutingStrategies.Tunnel);
            list.AddHandler(PointerReleasedEvent, (_, _) => _press = null, RoutingStrategies.Tunnel);
            DragDrop.AddDragOverHandler(list, OnDragOver);
            DragDrop.AddDropHandler(list, OnDrop);
        }
        RemoteList.KeyDown += (_, e) =>
        {
            // F2 renames the selected remote entry (as its context menu does).
            if (e.Key != Key.F2 || e.KeyModifiers != KeyModifiers.None || ViewModel is not { } vm || RemoteList.SelectedItem is not FileRow row) return;
            vm.RenameRemoteCommand.Execute(row);
            e.Handled = true;
        };
    }

    private SftpViewModel? ViewModel => DataContext as SftpViewModel;

    private static FileRow? RowAt(object? source) =>
        (source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext as FileRow;

    private async void OnDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (ViewModel is { } vm && RowAt(e.Source) is { } row) await vm.OpenAsync(row, remote: sender == RemoteList);
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var onRow = RowAt(e.Source) is not null;
        _press = onRow && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed ? e : null;
        _pressAt = e.GetPosition(this);
        _pressList = sender as ListBox;
    }

    private async void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_press is not { } press || _pressList is not { } list) return;
        var delta = e.GetPosition(this) - _pressAt;
        if (Math.Abs(delta.X) + Math.Abs(delta.Y) < 6) return;
        _press = null;
        if (list.SelectedItems is not { Count: > 0 }) return;

        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(PaneFormat, list == LocalList ? "local" : "remote"));
        await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Copy);
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        var pane = e.DataTransfer.TryGetValue(PaneFormat);
        var target = sender == LocalList ? "local" : "remote";
        e.DragEffects = (pane is not null && pane != target) || (pane is null && target == "remote" && e.DataTransfer.Contains(DataFormat.File))
            ? DragDropEffects.Copy
            : DragDropEffects.None;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (ViewModel is not { } vm) return;
        var pane = e.DataTransfer.TryGetValue(PaneFormat);
        if (sender == RemoteList && pane == "local")
            await vm.UploadPathsAsync(LocalList.SelectedItems!.OfType<FileRow>().Select(r => r.FullPath).ToList());
        else if (sender == LocalList && pane == "remote")
            await vm.DownloadRowsAsync(RemoteList.SelectedItems!.OfType<FileRow>().ToList());
        else if (sender == RemoteList && pane is null && e.DataTransfer.TryGetFiles() is { } files)
            await vm.UploadPathsAsync(files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList());
    }

    /// <summary>A path longer than the header shows its end: the current folder matters more than the root.</summary>
    private void OnCrumbsSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (sender is Control { Parent: ScrollViewer viewer }) Dispatcher.UIThread.Post(() => viewer.Offset = new Avalonia.Vector(viewer.Extent.Width, 0));
    }
}
