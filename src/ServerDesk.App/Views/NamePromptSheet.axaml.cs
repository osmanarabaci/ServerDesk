using Avalonia.Controls;
using Avalonia.Interactivity;

namespace ServerDesk.App.Views;

public sealed partial class NamePromptSheet : UserControl
{
    public NamePromptSheet() => InitializeComponent();

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        NameBox.Focus();
        NameBox.SelectAll();
    }
}
