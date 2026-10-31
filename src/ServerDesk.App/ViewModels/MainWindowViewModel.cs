using CommunityToolkit.Mvvm.ComponentModel;
using ServerDesk.Core;

namespace ServerDesk.App.ViewModels;

public sealed record NavigationItem(string Key, string Title);

public sealed partial class MainWindowViewModel : ObservableObject
{
    public MainWindowViewModel(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        DataRoot = paths.Root;
        SelectedItem = NavigationItems[0];
    }

    public IReadOnlyList<NavigationItem> NavigationItems { get; } =
    [
        new("dashboard", "Dashboard"),
        new("servers", "Sunucular"),
        new("terminal", "Terminal"),
        new("sftp", "SFTP"),
        new("databases", "Databases"),
        new("containers", "Containers"),
        new("commands", "Komutlar"),
    ];

    public string DataRoot { get; }

    [ObservableProperty]
    public partial NavigationItem SelectedItem { get; set; }
}
