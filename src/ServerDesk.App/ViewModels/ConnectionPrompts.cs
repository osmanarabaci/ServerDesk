using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerDesk.Core.Vault;
using ServerDesk.Infrastructure.Ssh;

namespace ServerDesk.App.ViewModels;

/// <summary>
/// Trust-on-first-use prompt for SSH host keys and RDP server certificates. An unknown key asks; a
/// changed key warns loudly and defaults to not connecting. The answer completes <see cref="Result"/>.
/// </summary>
public sealed partial class HostKeyPromptViewModel : ObservableObject, IPrompt<bool>
{
    private readonly TaskCompletionSource<bool> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public HostKeyPromptViewModel(SshHostKey key, HostKeyVerdict verdict)
        : this(key?.Host ?? "", key?.Port ?? 0, key?.Algorithm ?? "", key?.Fingerprint ?? "", verdict, isCertificate: false, subject: null)
    {
    }

    public HostKeyPromptViewModel(string host, int port, string algorithm, string fingerprint, HostKeyVerdict verdict,
        bool isCertificate, string? subject)
    {
        ArgumentNullException.ThrowIfNull(verdict);
        Host = host;
        Port = port;
        Algorithm = algorithm;
        Fingerprint = fingerprint;
        IsCertificate = isCertificate;
        Subject = subject;
        IsChanged = verdict.Status == HostKeyStatus.Changed;
        PreviousFingerprint = verdict.Previous?.Fingerprint;
        PreviousTrustedAt = verdict.Previous?.TrustedAt.ToLocalTime().ToString("d MMM yyyy HH:mm", System.Globalization.CultureInfo.GetCultureInfo("tr-TR"));
    }

    public string Host { get; }

    public int Port { get; }

    public string Algorithm { get; }

    public string Fingerprint { get; }

    public bool IsCertificate { get; }

    public string? Subject { get; }

    public bool HasSubject => !string.IsNullOrEmpty(Subject);

    public bool IsChanged { get; }

    public string? PreviousFingerprint { get; }

    public string? PreviousTrustedAt { get; }

    public string Address => Port is 22 or 3389 ? Host : $"{Host}:{Port}";

    private string What => IsCertificate ? "sertifikası" : "host key’i";

    public string Title => IsChanged ? $"{Address} sunucusunun {What} değişti" : $"{Address} sunucusuna ilk kez bağlanıyorsunuz";

    public string Description => (IsChanged, IsCertificate) switch
    {
        (true, _) => $"Sunucu daha önce güvendiğiniz {(IsCertificate ? "sertifikadan" : "anahtardan")} farklı bir {(IsCertificate ? "sertifika" : "anahtar")} gönderdi. Sunucu yeniden kurulmuş ya da {(IsCertificate ? "sertifikası" : "anahtarı")} yenilenmiş olabilir; ama biri araya girmiş de olabilir (MITM). Emin değilseniz bağlanmayın ve sistem yöneticisine danışın.",
        (false, true) => "Sunucunun TLS sertifikası doğrulanamadı (çoğu Windows sunucusu kendinden imzalı sertifika kullanır). Parmak izini sunucu yöneticisinden doğrulayın; güvenirseniz kasaya kaydedilir ve bir dahaki sefere sorulmaz.",
        _ => "Parmak izini sunucu yöneticisinden ya da konsoldan (ssh-keygen -lf /etc/ssh/ssh_host_*_key.pub) doğrulayın. Güvenirseniz anahtar kasaya kaydedilir ve bir dahaki sefere sorulmaz.",
    };

    public string TrustLabel => IsChanged ? (IsCertificate ? "Yeni sertifikaya güven" : "Yeni anahtara güven") : "Güven ve bağlan";

    public Task<bool> Result => _result.Task;

    /// <summary>How long a question must be on screen before it can be accepted.</summary>
    internal static readonly TimeSpan ArmDelay = TimeSpan.FromMilliseconds(800);

    /// <summary>
    /// False right after the question appears: a click or key meant for what was on screen before
    /// must not trust a server.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TrustCommand))]
    public partial bool IsArmed { get; private set; }

    private int _shown;

    /// <summary>The question came on screen (again); the delay starts over.</summary>
    internal void Shown()
    {
        IsArmed = false;
        var shown = ++_shown;
        Avalonia.Threading.DispatcherTimer.RunOnce(() =>
        {
            if (shown == _shown) IsArmed = true;
        }, ArmDelay);
    }

    [RelayCommand(CanExecute = nameof(IsArmed))]
    private void Trust() => _result.TrySetResult(true);

    [RelayCommand]
    private void Reject() => _result.TrySetResult(false);

    /// <summary>Esc or the vault locking: not trusted.</summary>
    void IPrompt.Cancel() => Reject();
}

/// <summary>One-time login for an endpoint without a usable profile; nothing is stored.</summary>
public sealed partial class CredentialPromptViewModel : ObservableObject, IPrompt<(string User, string Password)?>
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
    public void Cancel() => _result.TrySetResult(null);
}
