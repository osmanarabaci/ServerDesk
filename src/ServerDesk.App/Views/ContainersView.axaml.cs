using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Threading;
using ServerDesk.App.ViewModels;

namespace ServerDesk.App.Views;

public sealed partial class ContainersView : UserControl
{
    private DockerViewModel? _docker;
    private KubernetesViewModel? _kubernetes;

    public ContainersView() => InitializeComponent();

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_docker is not null) _docker.PropertyChanged -= OnDockerChanged;
        _docker = (DataContext as ContainersViewModel)?.Docker;
        if (_docker is not null) _docker.PropertyChanged += OnDockerChanged;
        if (_kubernetes is not null) _kubernetes.PropertyChanged -= OnKubernetesChanged;
        _kubernetes = (DataContext as ContainersViewModel)?.Kubernetes;
        if (_kubernetes is not null) _kubernetes.PropertyChanged += OnKubernetesChanged;
    }

    // Keep the newest log lines in view.
    private void OnDockerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DockerViewModel.Logs))
            Dispatcher.UIThread.Post(() => LogScroll.ScrollToEnd(), DispatcherPriority.Background);
    }

    private void OnKubernetesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(KubernetesViewModel.Logs))
            Dispatcher.UIThread.Post(() => PodLogScroll.ScrollToEnd(), DispatcherPriority.Background);
    }
}
