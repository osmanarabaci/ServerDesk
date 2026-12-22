using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerDesk.App.Services;
using ServerDesk.Infrastructure.Vault;

namespace ServerDesk.App.ViewModels;

/// <summary>
/// Lock screen. Unlocks the existing vault, or, when there is none yet, creates it (the design only
/// shows the unlock variant; creation reuses its look with a confirmation field).
/// </summary>
public sealed partial class LockViewModel : ObservableObject
{
    public const int MinimumPasswordLength = 8;

    private readonly VaultService _vault;

    public LockViewModel(VaultService vault)
    {
        ArgumentNullException.ThrowIfNull(vault);
        _vault = vault;
        IsCreating = !vault.Exists;
        VaultPathText = ShortenHome(vault.Path);
    }

    public bool IsCreating { get; private set; }

    public string Prompt => IsCreating
        ? "Sunucu kimlik bilgilerinizi korumak için bir ana parola belirleyin"
        : "Devam etmek için kasa ana parolasını girin";

    public string VaultPathText { get; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SubmitCommand), nameof(RestoreBackupCommand))]
    public partial string Password { get; set; } = "";

    [ObservableProperty]
    public partial string ConfirmPassword { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string Error { get; set; } = "";

    /// <summary>Why the vault locked by itself (auto-lock); empty after a manual lock.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNotice))]
    public partial string Notice { get; set; } = "";

    public bool HasNotice => Notice.Length > 0;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SubmitCommand), nameof(RestoreBackupCommand))]
    public partial bool IsBusy { get; set; }

    public bool HasError => Error.Length > 0;

    /// <summary>The vault file is damaged and its previous save can be tried.</summary>
    [ObservableProperty]
    public partial bool CanRestoreBackup { get; private set; }

    private bool CanSubmit() => !IsBusy && Password.Length > 0;

    /// <summary>Opens the previous save with the typed password and makes it the vault.</summary>
    [RelayCommand(CanExecute = nameof(CanSubmit))]
    private Task RestoreBackupAsync() => OpenAsync(() => _vault.RestoreBackupAsync(Password), isBackup: true);

    [RelayCommand(CanExecute = nameof(CanSubmit))]
    private async Task SubmitAsync()
    {
        Error = "";
        if (IsCreating)
        {
            if (Password.Length < MinimumPasswordLength)
            {
                Error = $"Ana parola en az {MinimumPasswordLength} karakter olmalı.";
                return;
            }
            if (Password != ConfirmPassword)
            {
                Error = "Parolalar eşleşmiyor.";
                return;
            }
        }

        await OpenAsync(() => IsCreating ? _vault.CreateAsync(Password) : _vault.UnlockAsync(Password), isBackup: false);
    }

    private async Task OpenAsync(Func<Task> open, bool isBackup)
    {
        Error = "";
        IsBusy = true;
        try
        {
            await open();
            Reset();
        }
        catch (VaultPasswordException)
        {
            Error = "Parola yanlış.";
        }
        catch (VaultCorruptedException)
        {
            CanRestoreBackup = !isBackup && _vault.HasBackup;
            Error = CanRestoreBackup ? "Kasa dosyası bozuk. Bir önceki kaydı açabilirsiniz." : "Kasa dosyası bozuk ve açılabilir bir yedeği yok.";
        }
        catch (VaultFormatException ex)
        {
            // Not for a vault of a newer ServerDesk: its previous save would replace a perfectly good file.
            CanRestoreBackup = !isBackup && ex.IsUnrecognized && _vault.HasBackup;
            Error = ex.Message;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error = $"Kasa dosyasına erişilemedi: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Clears typed secrets; called after unlocking and when the vault locks again.</summary>
    public void Reset()
    {
        Password = "";
        ConfirmPassword = "";
        Error = "";
        CanRestoreBackup = false;
        if (IsCreating && _vault.Exists)
        {
            IsCreating = false;
            OnPropertyChanged(nameof(IsCreating));
            OnPropertyChanged(nameof(Prompt));
        }
    }

    private static string ShortenHome(string path)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return path.StartsWith(home, StringComparison.Ordinal) ? "~" + path[home.Length..] : path;
    }
}
