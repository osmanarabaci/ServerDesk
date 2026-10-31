using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Data;
using ServerDesk.App.ViewModels;

namespace ServerDesk.App.Views;

/// <summary>Builds the result grid's columns per query (the column set changes with every result).</summary>
public sealed partial class DatabasesView : UserControl
{
    private DatabasesViewModel? _model;

    public DatabasesView() => InitializeComponent();

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_model is not null) _model.PropertyChanged -= OnModelChanged;
        _model = DataContext as DatabasesViewModel;
        if (_model is not null) _model.PropertyChanged += OnModelChanged;
        ShowResult();
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DatabasesViewModel.Rows)) ShowResult();
    }

    private void ShowResult()
    {
        ResultGrid.ItemsSource = null;
        ResultGrid.Columns.Clear();
        if (_model is null) return;
        for (var i = 0; i < _model.Columns.Count; i++)
            ResultGrid.Columns.Add(new DataGridTextColumn { Header = _model.Columns[i], Binding = new Binding($"[{i}]"), MaxWidth = 420 });
        ResultGrid.ItemsSource = _model.Rows;
    }
}
