using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using ServerDesk.App.ViewModels;

namespace ServerDesk.App.Views;

public sealed partial class ContainersView : UserControl
{
    private DockerViewModel? _docker;

    public ContainersView() => InitializeComponent();

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_docker is not null) _docker.PropertyChanged -= OnDockerChanged;
        _docker = (DataContext as ContainersViewModel)?.Docker;
        if (_docker is not null) _docker.PropertyChanged += OnDockerChanged;
    }

    // Keep the newest log lines in view.
    private void OnDockerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DockerViewModel.Logs))
            Dispatcher.UIThread.Post(() => LogScroll.ScrollToEnd(), DispatcherPriority.Background);
    }

    private void OnPodDoubleTapped(object? sender, TappedEventArgs e) =>
        (DataContext as ContainersViewModel)?.ActCommand.Execute(null);
}
