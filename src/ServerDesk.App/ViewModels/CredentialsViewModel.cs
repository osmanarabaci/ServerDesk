using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerDesk.App.Services;
using ServerDesk.Core.Vault;
using ServerDesk.Infrastructure.Vault;

namespace ServerDesk.App.ViewModels;

public sealed record CredentialItem(Guid Id, string Label, string Kind, string Icon, string Username, int Usage)
{
    public string UsageText => Usage == 0 ? "Kullanılmıyor" : $"{Usage} bağlantıda";

    public string Detail => Username.Length > 0 ? $"{Username} · {UsageText}" : UsageText;
}

/// <summary>Credential option for endpoint pickers; Id null means "no credential".</summary>
public sealed record CredentialOption(Guid? Id, string Label);

/// <summary>
/// Credential profiles sheet (opened from the sidebar vault row). Not in the design; it reuses the
/// sheet language. Secrets live only in the vault; the inventory stores credential ids.
/// </summary>
public sealed partial class CredentialsViewModel : ObservableObject
{
    private readonly VaultService _vault;
    private readonly InventoryStore _store;
    private readonly ClipboardService _clipboard;
    private readonly Func<Task<string?>> _pickKeyFile;
    private readonly Action<string> _toast;
    private readonly Action _close;
    private VaultCredential? _editing;

    public CredentialsViewModel(VaultService vault, InventoryStore store, ClipboardService clipboard,
        Func<Task<string?>> pickKeyFile, Action<string> toast, Action close)
    {
        _vault = vault;
        _store = store;
        _clipboard = clipboard;
        _pickKeyFile = pickKeyFile;
        _toast = toast;
        _close = close;
        Kind = Kinds[0];
        Reload();
        if (Items.Count > 0) SelectedItem = Items[0]; else New();
    }

    public IReadOnlyList<SegmentOption> Kinds { get; } = [new("password", "Parola"), new("key", "SSH anahtarı")];

    public ObservableCollection<CredentialItem> Items { get; } = [];

    [ObservableProperty]
    public partial CredentialItem? SelectedItem { get; set; }

    [ObservableProperty]
    public partial string Label { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPassword), nameof(IsKey))]
    public partial SegmentOption Kind { get; set; }

    [ObservableProperty]
    public partial string Username { get; set; } = "";

    [ObservableProperty]
    public partial string Password { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RevealIcon), nameof(PasswordChar), nameof(ShowKeyText), nameof(ShowKeySummary))]
    public partial bool IsRevealed { get; set; }

    [ObservableProperty]
    public partial string PrivateKey { get; set; } = "";

    [ObservableProperty]
    public partial string Passphrase { get; set; } = "";

    [ObservableProperty]
    public partial string KeyInfo { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string Error { get; set; } = "";

    [ObservableProperty]
    public partial bool IsConfirmingDelete { get; set; }

    [ObservableProperty]
    public partial string DeleteWarning { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsExisting), nameof(FormTitle), nameof(ShowKeyText), nameof(ShowKeySummary))]
    public partial bool IsNew { get; set; }

    /// <summary>A stored key stays hidden (type and fingerprint only) until revealed, like passwords.</summary>
    public bool ShowKeyText => IsNew || IsRevealed;

    public bool ShowKeySummary => !ShowKeyText;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial bool IsBusy { get; set; }

    public bool IsPassword => Kind.Key == "password";

    public bool IsKey => !IsPassword;

    public bool IsExisting => !IsNew;

    public bool HasError => Error.Length > 0;

    public string FormTitle => IsNew ? "Yeni kimlik profili" : "Kimlik profili";

    public string RevealIcon => IsRevealed ? "visibility_off" : "visibility";

    public char PasswordChar => IsRevealed ? '\0' : '•';

    public string CountText => $"{Items.Count} kimlik profili";

    partial void OnSelectedItemChanged(CredentialItem? value)
    {
        if (value is not null && _vault.Find(value.Id) is { } credential) Load(credential);
    }

    partial void OnPrivateKeyChanged(string value)
    {
        Error = "";
        UpdateKeyInfo();
    }

    partial void OnPassphraseChanged(string value)
    {
        Error = "";
        UpdateKeyInfo();
    }

    private void Reload()
    {
        var selected = SelectedItem?.Id;
        Items.Clear();
        foreach (var c in _vault.Credentials)
        {
            Items.Add(new CredentialItem(c.Id, c.Label, _vault.KindText(c), c.Kind == CredentialKind.Password ? "key" : "terminal",
                c.Username ?? "", _store.CountCredentialUsage(c.Id)));
        }
        OnPropertyChanged(nameof(CountText));
        if (selected is { } id) SelectedItem = Items.FirstOrDefault(i => i.Id == id);
    }

    private void Load(VaultCredential credential)
    {
        _editing = credential;
        IsNew = false;
        Label = credential.Label;
        Kind = credential.Kind == CredentialKind.Password ? Kinds[0] : Kinds[1];
        Username = credential.Username ?? "";
        Password = credential.Password ?? "";
        PrivateKey = credential.PrivateKey ?? "";
        Passphrase = credential.Passphrase ?? "";
        IsRevealed = false;
        Error = "";
        IsConfirmingDelete = false;
        UpdateKeyInfo();
    }

    private void UpdateKeyInfo()
    {
        if (PrivateKey.Trim().Length == 0)
        {
            KeyInfo = "";
            return;
        }
        try
        {
            var info = SshKeyInspector.Inspect(PrivateKey, Passphrase);
            KeyInfo = $"{info.ShortName} · {info.Fingerprint}";
        }
        catch (SshKeyException ex)
        {
            KeyInfo = ex.Message;
        }
    }

    [RelayCommand]
    private void New()
    {
        _editing = null;
        SelectedItem = null;
        IsNew = true;
        Label = "";
        Username = "";
        Password = "";
        PrivateKey = "";
        Passphrase = "";
        KeyInfo = "";
        IsRevealed = false;
        Error = "";
        IsConfirmingDelete = false;
    }

    [RelayCommand]
    private void ToggleReveal() => IsRevealed = !IsRevealed;

    [RelayCommand]
    private async Task CopyPasswordAsync()
    {
        if (Password.Length == 0) return;
        await _clipboard.CopySecretAsync(Password);
        _toast($"Parola kopyalandı · pano {ClipboardService.ClearAfter.TotalSeconds:0} sn sonra temizlenecek");
    }

    [RelayCommand]
    private async Task ImportKeyFileAsync()
    {
        try
        {
            if (await _pickKeyFile() is { } text)
            {
                PrivateKey = text;
                IsRevealed = true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error = $"Dosya okunamadı: {ex.Message}";
        }
    }

    /// <summary>Returns the error to show, or null when the form can be saved.</summary>
    internal string? Validate()
    {
        var label = Label.Trim();
        if (label.Length == 0) return "Profil adı gerekli.";
        if (_vault.Credentials.Any(c => c.Id != _editing?.Id && string.Equals(c.Label, label, StringComparison.OrdinalIgnoreCase)))
            return $"'{label}' adında bir profil zaten var.";
        if (IsPassword && Password.Length == 0) return "Parola gerekli.";
        if (IsKey)
        {
            try
            {
                SshKeyInspector.Inspect(PrivateKey, Passphrase);
            }
            catch (SshKeyException ex)
            {
                return ex.Message;
            }
        }
        return null;
    }

    private bool CanSave() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        if (Validate() is { } error)
        {
            Error = error;
            return;
        }

        IsBusy = true;
        try
        {
            var now = DateTimeOffset.Now;
            var credential = new VaultCredential(
                _editing?.Id ?? Guid.NewGuid(),
                IsPassword ? CredentialKind.Password : CredentialKind.SshKey,
                Label.Trim(),
                string.IsNullOrWhiteSpace(Username) ? null : Username.Trim(),
                IsPassword ? Password : null,
                IsKey ? PrivateKey.Trim() + "\n" : null,
                IsKey && Passphrase.Length > 0 ? Passphrase : null,
                _editing?.CreatedAt ?? now,
                now);
            await _vault.SaveCredentialAsync(credential);
            _editing = credential;
            IsNew = false;
            Error = "";
            Reload();
            SelectedItem = Items.FirstOrDefault(i => i.Id == credential.Id);
            _toast($"{credential.Label} kasaya kaydedildi");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error = $"Kasa kaydedilemedi: {ex.Message}";
        }
        catch (InvalidOperationException)
        {
            Error = "Kasa kilitlendi; profil kaydedilmedi."; // locked while saving (ObjectDisposedException included)
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (_editing is not { } credential) return;
        if (!IsConfirmingDelete)
        {
            var usage = _store.CountCredentialUsage(credential.Id);
            DeleteWarning = usage == 0
                ? "Profil kasadan silinecek."
                : $"{usage} bağlantıda kullanılıyor; silinirse bu bağlantılar kimliksiz kalır.";
            IsConfirmingDelete = true;
            return;
        }

        try
        {
            await _store.UnassignCredentialAsync(credential.Id);
            await _vault.DeleteCredentialAsync(credential.Id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Error = $"Profil silinemedi: {ex.Message}";
            return;
        }
        _toast($"{credential.Label} silindi");
        Reload();
        if (Items.Count > 0) SelectedItem = Items[0]; else New();
    }

    [RelayCommand]
    private void CancelDelete() => IsConfirmingDelete = false;

    [RelayCommand]
    private void Close() => _close();
}
