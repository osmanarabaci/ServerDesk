using Avalonia.Controls;
using Avalonia.Interactivity;

namespace ServerDesk.App.Views;

public sealed partial class CriticalConfirmSheet : UserControl
{
    public CriticalConfirmSheet() => InitializeComponent();

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        if (TypedBox.IsEffectivelyVisible) TypedBox.Focus();
    }
}
