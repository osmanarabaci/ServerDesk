using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerDesk.Core.Files;

namespace ServerDesk.App.ViewModels;

/// <summary>Asks for one file or folder name (new folder, rename). The result is null when cancelled.</summary>
public sealed partial class NamePromptViewModel : ObservableObject, IPrompt<string?>
{
    private readonly TaskCompletionSource<string?> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Func<string, string?> _validate;

    /// <param name="validate">Returns an error message, or null when the name can be used.</param>
    public NamePromptViewModel(string title, string confirmText, string initial, Func<string, string?> validate)
    {
        Title = title;
        ConfirmText = confirmText;
        Name = initial;
        _validate = validate;
    }

    public string Title { get; }

    public string ConfirmText { get; }

    [ObservableProperty]
    public partial string Name { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string Error { get; set; } = "";

    public bool HasError => Error.Length > 0;

    public Task<string?> Result => _result.Task;

    [RelayCommand]
    private void Confirm()
    {
        var name = Name.Trim();
        var error = FileNames.IsSafe(name) ? _validate(name) : "Geçerli bir ad yazın; / ve \\ kullanılamaz.";
        if (error is not null)
        {
            Error = error;
            return;
        }
        _result.TrySetResult(name);
    }

    [RelayCommand]
    public void Cancel() => _result.TrySetResult(null);
}

/// <summary>The answer to a name conflict; <see cref="ApplyToAll"/> reuses it for the rest of the batch.</summary>
public sealed record ConflictAnswer(ConflictChoice Choice, bool ApplyToAll);

/// <summary>"Aynı adlı dosya var" during a transfer. Null result cancels the whole batch.</summary>
public sealed partial class ConflictPromptViewModel : ObservableObject, IPrompt<ConflictAnswer?>
{
    private readonly TaskCompletionSource<ConflictAnswer?> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ConflictPromptViewModel(string name, string where, string existing, string incoming, int remaining)
    {
        Name = name;
        Where = where;
        Existing = existing;
        Incoming = incoming;
        Remaining = remaining;
    }

    public string Name { get; }

    public string Where { get; }

    public string Existing { get; }

    public string Incoming { get; }

    public int Remaining { get; }

    public bool HasMore => Remaining > 1;

    public string ApplyText => $"Kalan {Remaining} çakışmaya da uygula";

    [ObservableProperty]
    public partial bool ApplyToAll { get; set; }

    public Task<ConflictAnswer?> Result => _result.Task;

    [RelayCommand]
    private void Overwrite() => _result.TrySetResult(new ConflictAnswer(ConflictChoice.Overwrite, ApplyToAll));

    [RelayCommand]
    private void Skip() => _result.TrySetResult(new ConflictAnswer(ConflictChoice.Skip, ApplyToAll));

    [RelayCommand]
    public void Cancel() => _result.TrySetResult(null);
}
