using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerDesk.App.Services;
using ServerDesk.Core.Inventory;

namespace ServerDesk.App.ViewModels;

public sealed record WorkspaceListItem(Guid Id, string Name, string Description, int Count);

/// <summary>"Workspace olarak kaydet" sheet. Saving under an existing name replaces that workspace.</summary>
public sealed partial class WorkspaceSaveViewModel : ObservableObject
{
    private readonly InventoryStore _store;
    private readonly Func<string, string?, Workspace> _build;
    private readonly Action<Workspace?> _close;

    public WorkspaceSaveViewModel(InventoryStore store, int sessionCount, int unsavedCount, Func<string, string?, Workspace> build, Action<Workspace?> close)
    {
        _store = store;
        _build = build;
        _close = close;
        SessionCount = sessionCount;
        UnsavedCount = unsavedCount;
    }

    public int SessionCount { get; }

    public int UnsavedCount { get; }

    public string Summary => UnsavedCount == 0
        ? $"{SessionCount} oturum ve bölme düzeni kaydedilecek."
        : $"{SessionCount} oturum kaydedilecek; envanterde olmayan {UnsavedCount} Quick Connect oturumu dahil edilmez.";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReplacesExisting))]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    public partial string Description { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string Error { get; set; } = "";

    public bool HasError => Error.Length > 0;

    public bool ReplacesExisting => Existing is not null;

    private Workspace? Existing => _store.UserWorkspaces.FirstOrDefault(w => string.Equals(w.Name, Name.Trim(), StringComparison.OrdinalIgnoreCase));

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (Name.Trim().Length == 0)
        {
            Error = "Workspace adı gerekli.";
            return;
        }
        if (SessionCount == 0)
        {
            Error = "Kaydedilecek, envanterdeki bir sunucuya ait oturum yok.";
            return;
        }
        var workspace = _build(Name.Trim(), string.IsNullOrWhiteSpace(Description) ? null : Description.Trim());
        if (Existing is { } existing) workspace = workspace with { Id = existing.Id };
        try
        {
            await _store.SaveWorkspaceAsync(workspace);
            _close(workspace);
        }
        catch (InventoryConflictException ex)
        {
            Error = ex.Message;
        }
    }

    [RelayCommand]
    private void Cancel() => _close(null);
}
