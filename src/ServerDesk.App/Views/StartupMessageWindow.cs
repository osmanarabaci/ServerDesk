using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace ServerDesk.App.Views;

/// <summary>Shown instead of the main window when ServerDesk cannot start, so it never just disappears.</summary>
public sealed class StartupMessageWindow : Window
{
    public StartupMessageWindow(string title, string message)
    {
        Title = "ServerDesk";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var close = new Button { Content = "Kapat", HorizontalAlignment = HorizontalAlignment.Right, IsDefault = true, IsCancel = true };
        close.Click += (_, _) => Close();
        Content = new StackPanel
        {
            Margin = new Thickness(24),
            Spacing = 12,
            Children =
            {
                new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap },
                new SelectableTextBlock { Text = message, FontSize = 13, TextWrapping = TextWrapping.Wrap },
                close,
            },
        };
    }
}
