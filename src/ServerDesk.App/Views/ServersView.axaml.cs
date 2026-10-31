using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using ServerDesk.App.ViewModels;

namespace ServerDesk.App.Views;

public sealed partial class ServersView : UserControl
{
    /// <summary>Ids of the dragged servers, comma-separated; the sidebar's groups accept it.</summary>
    public static readonly DataFormat<string> ServersFormat = DataFormat.CreateStringApplicationFormat("serverdesk-servers");

    // DoDragDropAsync needs the press event; the drag starts once the pointer has moved a little.
    private PointerPressedEventArgs? _press;
    private Point _pressAt;

    // A press on a row that is part of a multiple selection keeps the selection, so all of it can be
    // dragged; released without a drag, it selects just that row.
    private ServerRowViewModel? _collapseTo;

    public ServersView()
    {
        InitializeComponent();
        Rows.AddHandler(PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel);
        Rows.AddHandler(PointerMovedEvent, OnPointerMoved, RoutingStrategies.Tunnel);
        Rows.AddHandler(PointerReleasedEvent, OnPointerReleased, RoutingStrategies.Tunnel);
    }

    private ServersViewModel? ViewModel => DataContext as ServersViewModel;

    /// <summary>Double-click opens the detail page (design: onDoubleClick → detail).</summary>
    private void OnRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (ViewModel is { } vm && vm.SelectedRow is { } row)
            vm.OpenDetailCommand.Execute(row);
    }

    private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e) =>
        ViewModel?.SetSelectedRows(Rows.SelectedItems?.OfType<ServerRowViewModel>().ToList() ?? []);

    /// <summary>
    /// Enter opens the primary connection, ⌘Enter (Ctrl+Enter) the detail page; ⌫ (macOS) or Delete
    /// removes the selected servers after the confirmation.
    /// </summary>
    private void OnRowsKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && ViewModel is { SelectedRow: { } row } list)
        {
            var command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
            if (e.KeyModifiers == command) list.OpenDetailCommand.Execute(row);
            else if (e.KeyModifiers == KeyModifiers.None) _ = list.ConnectCommand.ExecuteAsync(row);
            else return;
            e.Handled = true;
            return;
        }
        if (e.Key is not (Key.Delete or Key.Back) || e.KeyModifiers != KeyModifiers.None || ViewModel is not { } vm) return;
        if (vm.DeleteCommand.CanExecute(null)) vm.DeleteCommand.Execute(null);
        e.Handled = true;
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var row = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext as ServerRowViewModel;
        var onButton = (e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is not null; // the star
        _press = row is not null && !onButton && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed ? e : null;
        _pressAt = e.GetPosition(this);
        _collapseTo = null;
        if (_press is not null && e.KeyModifiers == KeyModifiers.None && ViewModel is { HasMultipleSelection: true } vm && vm.SelectedRows.Contains(row!))
        {
            _collapseTo = row;
            e.Handled = true;
        }
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_collapseTo is { } row && _press is not null)
        {
            Rows.SelectedItems?.Clear();
            Rows.SelectedItem = row;
        }
        _press = null;
        _collapseTo = null;
    }

    private async void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_press is not { } press || ViewModel is not { } vm) return;
        var delta = e.GetPosition(this) - _pressAt;
        if (Math.Abs(delta.X) + Math.Abs(delta.Y) < 6) return;
        _press = null;
        _collapseTo = null;
        IReadOnlyList<ServerRowViewModel> rows = vm.SelectedRows.Count > 0 ? vm.SelectedRows : vm.SelectedRow is { } one ? [one] : [];
        if (rows.Count == 0) return;

        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(ServersFormat, string.Join(',', rows.Select(r => r.Id))));
        await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Move);
    }
}
