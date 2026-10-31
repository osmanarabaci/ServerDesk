using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using ServerDesk.App.ViewModels;

namespace ServerDesk.App.Views;

public sealed partial class CommandRunSheet : UserControl
{
    private CommandRunViewModel? _run;

    public CommandRunSheet() => InitializeComponent();

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        CommandBox.Focus();
        CommandBox.CaretIndex = CommandBox.Text?.Length ?? 0;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_run is not null) _run.PropertyChanged -= OnRunChanged;
        _run = DataContext as CommandRunViewModel;
        if (_run is not null) _run.PropertyChanged += OnRunChanged;
    }

    // Follow the output while it streams.
    private void OnRunChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CommandRunViewModel.Output))
            Dispatcher.UIThread.Post(() => OutputScroll.ScrollToEnd(), DispatcherPriority.Background);
    }
}
