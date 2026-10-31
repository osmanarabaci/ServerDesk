using Avalonia.Controls;
using Avalonia.Interactivity;
using ServerDesk.App.ViewModels;

namespace ServerDesk.App.Views;

public sealed partial class CredentialPromptSheet : UserControl
{
    public CredentialPromptSheet() => InitializeComponent();

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        if (DataContext is CredentialPromptViewModel { AskPassword: true } vm && vm.Username.Length > 0)
            PasswordBox.Focus();
        else
            UserBox.Focus();
    }
}
