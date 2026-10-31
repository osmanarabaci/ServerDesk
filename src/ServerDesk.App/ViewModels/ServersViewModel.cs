using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerDesk.App.Services;
using ServerDesk.Core.Inventory;

namespace ServerDesk.App.ViewModels;

public sealed record EnvironmentFilterOption(string Label, ServerEnvironment? Environment);

/// <summary>Servers page: environment segment, group chip, favorites, search, list and selection panel.</summary>
public sealed partial class ServersViewModel : ObservableObject
{
    private readonly InventoryStore _store;
    private readonly IShellNavigator _navigator;
    private readonly VaultService? _vault;
    private readonly HealthMonitor? _health;

    public ServersViewModel(InventoryStore store, IShellNavigator navigator, VaultService? vault = null, HealthMonitor? health = null)
    {
        _health = health;
        if (health is not null) health.Changed += (_, _) => Refresh();
        _vault = vault;
        if (vault is not null) vault.CredentialsChanged += (_, _) => Refresh();
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(navigator);
        _store = store;
        _navigator = navigator;
        SelectedEnvironmentFilter = EnvironmentFilters[0];
        _store.Changed += (_, _) => Refresh();
    }

    public IReadOnlyList<EnvironmentFilterOption> EnvironmentFilters { get; } =
    [
        new("Tümü", null),
        new("PRD", ServerEnvironment.Production),
        new("STG", ServerEnvironment.Staging),
        new("DEV", ServerEnvironment.Development),
        new("TEST", ServerEnvironment.Test),
    ];

    public ObservableCollection<ServerRowViewModel> Rows { get; } = [];

    [ObservableProperty]
    public partial EnvironmentFilterOption SelectedEnvironmentFilter { get; set; }

    [ObservableProperty]
    public partial bool FavoritesOnly { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasGroupFilter), nameof(GroupFilterLabel))]
    public partial Guid? GroupFilter { get; set; }

    [ObservableProperty]
    public partial string Query { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(HasSingleSelection))]
    public partial ServerRowViewModel? SelectedRow { get; set; }

    [ObservableProperty]
    public partial string CountText { get; set; } = "";

    [ObservableProperty]
    public partial bool IsInventoryEmpty { get; set; }

    [ObservableProperty]
    public partial bool HasNoMatches { get; set; }

    public bool HasSelection => SelectedRow is not null;

    /// <summary>Rows selected in the list (several with ⌘/Ctrl or Shift); the panel shows them when more than one.</summary>
    public IReadOnlyList<ServerRowViewModel> SelectedRows { get; private set; } = [];

    public bool HasMultipleSelection => SelectedRows.Count > 1;

    public bool HasSingleSelection => HasSelection && !HasMultipleSelection;

    public string SelectionText => $"{SelectedRows.Count} sunucu seçili";

    /// <summary>Called by the view when the list selection changes.</summary>
    public void SetSelectedRows(IReadOnlyList<ServerRowViewModel> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        SelectedRows = rows;
        OnPropertyChanged(nameof(SelectedRows));
        OnPropertyChanged(nameof(HasMultipleSelection));
        OnPropertyChanged(nameof(HasSingleSelection));
        OnPropertyChanged(nameof(SelectionText));
    }

    public bool HasGroupFilter => GroupFilter is not null;

    public string GroupFilterLabel => _store.Search.GroupPath(GroupFilter);

#if DEBUG
    public bool CanSeedSample => true;
#else
    public bool CanSeedSample => false;
#endif

    partial void OnSelectedEnvironmentFilterChanged(EnvironmentFilterOption value) => Refresh();

    partial void OnFavoritesOnlyChanged(bool value) => Refresh();

    partial void OnGroupFilterChanged(Guid? value) => Refresh();

    partial void OnQueryChanged(string value) => Refresh();

    public void Refresh()
    {
        var selectedId = SelectedRow?.Id;
        var search = _store.Search;
        var tagNames = _store.Snapshot.Tags.ToDictionary(t => t.Id, t => t.Name);
        var servers = search.Filter(new InventoryFilter(Query, SelectedEnvironmentFilter?.Environment, FavoritesOnly, GroupFilter));

        Rows.Clear();
        for (var i = 0; i < servers.Count; i++)
        {
            var server = servers[i];
            var tags = string.Join(" · ", server.TagIds.Select(id => tagNames.GetValueOrDefault(id)).OfType<string>());
            Rows.Add(new ServerRowViewModel(server, search.GroupPath(server.GroupId), tags, i % 2 == 1, id => _vault?.DisplayName(id),
                _health?.Latest(server.Id)));
        }

        SelectedRow = Rows.FirstOrDefault(r => r.Id == selectedId) ?? Rows.FirstOrDefault();
        var total = _store.Snapshot.Servers.Count;
        CountText = $"{Rows.Count} / {total} sunucu";
        IsInventoryEmpty = total == 0;
        HasNoMatches = total > 0 && Rows.Count == 0;
        OnPropertyChanged(nameof(GroupFilterLabel));
    }

    public void Select(Guid serverId)
    {
        if (Rows.FirstOrDefault(r => r.Id == serverId) is { } row) SelectedRow = row;
    }

    [RelayCommand]
    private void ClearGroupFilter() => GroupFilter = null;

    [RelayCommand]
    private void ToggleFavoritesOnly() => FavoritesOnly = !FavoritesOnly;

    [RelayCommand]
    private async Task ToggleFavoriteAsync(ServerRowViewModel? row)
    {
        if (row is null) return;
        await _store.ToggleFavoriteAsync(row.Id);
    }

    [RelayCommand]
    private void OpenDetail(ServerRowViewModel? row)
    {
        if (row is not null) _navigator.OpenDetail(row.Id);
    }

    [RelayCommand]
    private void Add() => _navigator.OpenEditor(null);

    [RelayCommand]
    private void Edit(ServerRowViewModel? row)
    {
        if (row is not null) _navigator.OpenEditor(row.Server);
    }

    [RelayCommand]
    private void Duplicate(ServerRowViewModel? row)
    {
        if (row is not null) _navigator.DuplicateServer(row.Server);
    }

    /// <summary>Deletes the given row, or the whole selection when the row is part of it (or none is given).</summary>
    [RelayCommand]
    private async Task DeleteAsync(ServerRowViewModel? row)
    {
        var rows = row is null || SelectedRows.Contains(row) ? SelectedRows : [row];
        if (rows.Count == 0 && SelectedRow is { } single) rows = [single];
        await _navigator.DeleteServersAsync(rows.Select(r => r.Server).ToList());
    }

    [RelayCommand]
    private async Task ConnectAsync(ServerRowViewModel? row)
    {
        if (row is not null) await _navigator.ConnectAsync(row.Server, row.PrimaryEndpoint);
    }

    [RelayCommand]
    private async Task SeedSampleAsync()
    {
        await _store.SeedSampleAsync(250);
        _navigator.ShowToast("250 örnek sunucu yüklendi");
    }
}
