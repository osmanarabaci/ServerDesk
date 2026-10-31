using Avalonia.Controls;
using Avalonia.Interactivity;

namespace ServerDesk.App.Views;

public sealed partial class ServerEditorSheet : UserControl
{
    public ServerEditorSheet() => InitializeComponent();

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        NameBox.Focus();
    }
}
