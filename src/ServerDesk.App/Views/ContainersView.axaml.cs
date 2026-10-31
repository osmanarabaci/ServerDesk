using Avalonia.Controls;
using Avalonia.Input;
using ServerDesk.App.ViewModels;

namespace ServerDesk.App.Views;

public sealed partial class ContainersView : UserControl
{
    public ContainersView() => InitializeComponent();

    private void OnRowDoubleTapped(object? sender, TappedEventArgs e) =>
        (DataContext as ContainersViewModel)?.ActCommand.Execute(null);
}
