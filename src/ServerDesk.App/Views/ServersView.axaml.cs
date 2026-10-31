using Avalonia.Controls;
using Avalonia.Input;
using ServerDesk.App.ViewModels;

namespace ServerDesk.App.Views;

public sealed partial class ServersView : UserControl
{
    public ServersView() => InitializeComponent();

    /// <summary>Double-click opens the detail page (design: onDoubleClick → detail).</summary>
    private void OnRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is ServersViewModel vm && vm.SelectedRow is { } row)
            vm.OpenDetailCommand.Execute(row);
    }
}
