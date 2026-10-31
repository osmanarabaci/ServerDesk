using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerDesk.App.Presentation;
using ServerDesk.Core.Inventory;

namespace ServerDesk.App.ViewModels;

/// <summary>A server in the import preview; unticked rows are not imported.</summary>
public sealed partial class ImportRow : ObservableObject
{
    public ImportRow(ImportCandidate candidate, bool exists, string group, string? profile)
    {
        Candidate = candidate;
        Exists = exists;
        Group = group;
        Profile = profile;
        IsSelected = true;
    }

    public ImportCandidate Candidate { get; }

    public bool Exists { get; }

    public string Name => Candidate.Name;

    public string Address => Candidate.Host + " · " + string.Join(", ", Candidate.Endpoints.Select(e => $"{OsText.ProtocolName(e.Protocol)} :{e.Port}"));

    public EnvironmentStyle Environment => EnvironmentStyle.For(Candidate.Environment);

    public string Group { get; }

    /// <summary>The vault profile matched by the ~/.ssh/config user, or what happens without one.</summary>
    public string? Profile { get; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    /// <summary>"Yeni", "Var · güncellenecek" or "Var · atlanacak" (depends on the sheet's option).</summary>
    [ObservableProperty]
    public partial string Status { get; private set; } = "";

    internal void SetStatus(string status) => Status = status;
}

public sealed record ImportGroupChoice(Guid? Id, string Label, bool FromSource);

/// <summary>Preview of ~/.ssh/config or CSV servers: pick rows, the group, and what happens to existing names.</summary>
public sealed partial class ImportViewModel : ObservableObject, IPrompt<bool>
{
    private readonly TaskCompletionSource<bool> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Func<IReadOnlyList<ImportCandidate>, bool, Guid?, Task<string>> _import;

    /// <param name="import">Imports the chosen rows (update existing, target group or null for the source groups) and returns the summary.</param>
    public ImportViewModel(string title, string source, ImportResult result, IReadOnlyList<ImportRow> rows, IReadOnlyList<ImportGroupChoice> groups,
        Func<IReadOnlyList<ImportCandidate>, bool, Guid?, Task<string>> import)
    {
        ArgumentNullException.ThrowIfNull(result);
        Title = title;
        Source = source;
        _import = import;
        Rows = new ObservableCollection<ImportRow>(rows);
        foreach (var row in Rows)
            row.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ImportRow.IsSelected)) Refresh();
            };
        Problems = result.Problems.Select(p => $"Satır {p.Line}: {p.Message}").ToList();
        Groups = groups;
        Group = groups[0];
        Refresh();
    }

    public string Title { get; }

    public string Source { get; }

    public ObservableCollection<ImportRow> Rows { get; }

    public IReadOnlyList<string> Problems { get; }

    public bool HasProblems => Problems.Count > 0;

    public bool HasRows => Rows.Count > 0;

    public bool HasExisting => Rows.Any(r => r.Exists);

    public IReadOnlyList<ImportGroupChoice> Groups { get; }

    [ObservableProperty]
    public partial ImportGroupChoice Group { get; set; }

    [ObservableProperty]
    public partial bool UpdateExisting { get; set; }

    partial void OnUpdateExistingChanged(bool value) => Refresh();

    [ObservableProperty]
    public partial string Summary { get; private set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ImportCommand))]
    public partial int Count { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ImportCommand))]
    public partial bool IsBusy { get; private set; }

    public string StatusOf(ImportRow row) => row.Exists ? UpdateExisting ? "Var · güncellenecek" : "Var · atlanacak" : "Yeni";

    /// <summary>Rows that will change something: ticked, and not an existing name being skipped.</summary>
    private List<ImportRow> Effective() => Rows.Where(r => r.IsSelected && (!r.Exists || UpdateExisting)).ToList();

    private void Refresh()
    {
        var effective = Effective();
        Count = effective.Count;
        var added = effective.Count(r => !r.Exists);
        var updated = effective.Count - added;
        Summary = updated > 0 ? $"{added} yeni, {updated} güncelleme" : $"{added} yeni sunucu";
        foreach (var row in Rows) row.SetStatus(StatusOf(row));
    }

    [RelayCommand]
    private void SelectAll(bool select)
    {
        foreach (var row in Rows) row.IsSelected = select;
    }

    private bool CanImport() => Count > 0 && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanImport))]
    private async Task ImportAsync()
    {
        IsBusy = true;
        try
        {
            var chosen = Rows.Where(r => r.IsSelected).Select(r => r.Candidate).ToList();
            Summary = await _import(chosen, UpdateExisting, Group.FromSource ? null : Group.Id);
            _result.TrySetResult(true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public Task<bool> Result => _result.Task;

    [RelayCommand]
    public void Cancel() => _result.TrySetResult(false);
}
