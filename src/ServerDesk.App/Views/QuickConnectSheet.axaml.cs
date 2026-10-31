using Avalonia.Controls;
using Avalonia.Interactivity;

namespace ServerDesk.App.Views;

public sealed partial class QuickConnectSheet : UserControl
{
    public QuickConnectSheet() => InitializeComponent();

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        HostBox.Focus();
    }
}
