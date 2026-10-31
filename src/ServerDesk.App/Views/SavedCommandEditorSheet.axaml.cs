using Avalonia.Controls;
using Avalonia.Interactivity;

namespace ServerDesk.App.Views;

public sealed partial class SavedCommandEditorSheet : UserControl
{
    public SavedCommandEditorSheet() => InitializeComponent();

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        NameBox.Focus();
    }
}
