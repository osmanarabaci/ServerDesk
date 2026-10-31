using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerDesk.Core.Vault;
using ServerDesk.Infrastructure.Ssh;

namespace ServerDesk.App.ViewModels;

/// <summary>
/// Trust-on-first-use prompt. An unknown key asks; a changed key warns loudly and defaults to not
/// connecting. The answer completes <see cref="Result"/>.
/// </summary>
public sealed partial class HostKeyPromptViewModel : ObservableObject
{
    private readonly TaskCompletionSource<bool> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public HostKeyPromptViewModel(SshHostKey key, HostKeyVerdict verdict)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(verdict);
        Key = key;
        IsChanged = verdict.Status == HostKeyStatus.Changed;
        PreviousFingerprint = verdict.Previous?.Fingerprint;
        PreviousTrustedAt = verdict.Previous?.TrustedAt.ToLocalTime().ToString("d MMM yyyy HH:mm", System.Globalization.CultureInfo.GetCultureInfo("tr-TR"));
    }

    public SshHostKey Key { get; }

    public bool IsChanged { get; }

    public string? PreviousFingerprint { get; }

    public string? PreviousTrustedAt { get; }

    public string Address => Key.Port == 22 ? Key.Host : $"{Key.Host}:{Key.Port}";

    public string Title => IsChanged ? $"{Address} sunucusunun host key’i değişti" : $"{Address} sunucusuna ilk kez bağlanıyorsunuz";

    public string Description => IsChanged
        ? "Sunucu daha önce güvendiğiniz anahtardan farklı bir anahtar gönderdi. Sunucu yeniden kurulmuş olabilir; ama biri araya girmiş de olabilir (MITM). Emin değilseniz bağlanmayın ve sistem yöneticisine danışın."
        : "Parmak izini sunucu yöneticisinden ya da konsoldan (ssh-keygen -lf /etc/ssh/ssh_host_*_key.pub) doğrulayın. Güvenirseniz anahtar kasaya kaydedilir ve bir dahaki sefere sorulmaz.";

    public string TrustLabel => IsChanged ? "Yeni anahtara güven" : "Güven ve bağlan";

    public Task<bool> Result => _result.Task;

    [RelayCommand]
    private void Trust() => _result.TrySetResult(true);

    [RelayCommand]
    private void Reject() => _result.TrySetResult(false);
}

/// <summary>One-time login for an endpoint without a usable profile; nothing is stored.</summary>
public sealed partial class CredentialPromptViewModel : ObservableObject
{
    private readonly TaskCompletionSource<(string User, string Password)?> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public CredentialPromptViewModel(string address, string? user, bool askPassword)
    {
        Address = address;
        Username = user ?? "";
        AskPassword = askPassword;
    }

    public string Address { get; }

    public bool AskPassword { get; }

    [ObservableProperty]
    public partial string Username { get; set; }

    [ObservableProperty]
    public partial string Password { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string Error { get; set; } = "";

    public bool HasError => Error.Length > 0;

    public Task<(string User, string Password)?> Result => _result.Task;

    [RelayCommand]
    private void Connect()
    {
        if (string.IsNullOrWhiteSpace(Username))
        {
            Error = "Kullanıcı adı gerekli.";
            return;
        }
        _result.TrySetResult((Username.Trim(), Password));
    }

    [RelayCommand]
    private void Cancel() => _result.TrySetResult(null);
}
