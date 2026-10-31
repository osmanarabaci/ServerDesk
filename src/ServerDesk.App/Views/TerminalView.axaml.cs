using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Input;
using ServerDesk.App.ViewModels;

namespace ServerDesk.App.Views;

/// <summary>
/// Hosts one <see cref="TerminalPane"/> per session and only moves/hides them: recreating a pane
/// would recreate its native webview and lose the scrollback.
/// </summary>
public sealed partial class TerminalView : UserControl
{
    private readonly Dictionary<TerminalSessionViewModel, TerminalPane> _panes = [];
    private TerminalViewModel? _vm;

    public TerminalView() => InitializeComponent();

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null)
        {
            _vm.Sessions.CollectionChanged -= OnSessionsChanged;
            _vm.LayoutChanged -= OnLayoutChanged;
        }
        _vm = DataContext as TerminalViewModel;
        if (_vm is null) return;
        _vm.Sessions.CollectionChanged += OnSessionsChanged;
        _vm.LayoutChanged += OnLayoutChanged;
        foreach (var session in _vm.Sessions) AddPane(session);
        Layout();
    }

    private void OnSessionsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        foreach (var session in e.OldItems?.OfType<TerminalSessionViewModel>() ?? [])
        {
            if (_panes.Remove(session, out var pane)) PaneHost.Children.Remove(pane);
        }
        foreach (var session in e.NewItems?.OfType<TerminalSessionViewModel>() ?? []) AddPane(session);
        Layout();
    }

    private void OnLayoutChanged(object? sender, EventArgs e) => Layout();

    private void AddPane(TerminalSessionViewModel session)
    {
        if (_panes.ContainsKey(session)) return;
        var pane = new TerminalPane { DataContext = session, IsVisible = false };
        _panes[session] = pane;
        PaneHost.Children.Add(pane);
    }

    /// <summary>Active session on the left; with Böl, the secondary (or the empty hint) on the right.</summary>
    private void Layout()
    {
        if (_vm is null) return;
        var split = _vm.IsSplit;
        var obscured = _vm.IsObscured;
        PaneHost.ColumnDefinitions[1].Width = new GridLength(split ? 1 : 0);
        PaneHost.ColumnDefinitions[2].Width = split ? new GridLength(1, GridUnitType.Star) : new GridLength(0);

        foreach (var (session, pane) in _panes)
        {
            var left = session == _vm.Active;
            var right = split && session == _vm.Secondary;
            pane.IsVisible = !obscured && (left || right);
            Grid.SetColumn(pane, right ? 2 : 0);
        }
        EmptyPane.IsVisible = !obscured && split && _vm.Secondary is null;
    }

    private void OnTabPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { DataContext: TerminalSessionViewModel session } && _vm is not null)
            _vm.SelectCommand.Execute(session);
    }
}
