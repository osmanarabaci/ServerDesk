using Avalonia.Controls;
using Avalonia.Interactivity;
using ServerDesk.App.ViewModels;

namespace ServerDesk.App.Views;

public sealed partial class ServerDetailView : UserControl
{
    public ServerDetailView() => InitializeComponent();

    /// <summary>"⋯" opens the server's right-click menu under the button.</summary>
    private void OnMoreClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ServerDetailViewModel { Row: { } row } || TopLevel.GetTopLevel(this)?.DataContext is not ShellViewModel shell) return;
        new ContextMenu { ItemsSource = ServerMenu.Items(shell, row.Server), Placement = PlacementMode.BottomEdgeAlignedRight }.Open(MoreButton);
    }
}
