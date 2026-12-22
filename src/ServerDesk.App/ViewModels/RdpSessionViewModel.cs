using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerDesk.Core.Inventory;
using ServerDesk.Infrastructure.Rdp;

namespace ServerDesk.App.ViewModels;

public sealed record ResolutionOption(string Label, int Width, int Height)
{
    public bool IsFit => Width == 0;
}

/// <summary>
/// One RDP tab (design: isRdp pane). Connects with FreeRDP once the pane knows its size; the
/// server certificate is checked against the vault like SSH host keys.
/// </summary>
public sealed partial class RdpSessionViewModel : SessionViewModel
{
    private readonly string _user;
    private readonly string? _domain;
    private readonly string _password;
    private readonly Func<RdpCertificate, Task<bool>> _verifyCertificate;
    private int _fitWidth = 1280;
    private int _fitHeight = 800;

    public RdpSessionViewModel(string title, ServerEnvironment environment, bool isSaved, string host, int port, string user,
        string password, Func<RdpCertificate, Task<bool>> verifyCertificate, Action<SessionViewModel> saveToInventory)
        : base(title, environment, isSaved, host, port, saveToInventory)
    {
        (_domain, _user) = SplitDomain(user);
        _password = password;
        _verifyCertificate = verifyCertificate;
        Resolution = Resolutions[0];
    }

    public override string Kind => "RDP";

    protected override string ConnectedText =>
        $"RDP · {(_domain is null ? "" : _domain + "\\")}{_user}@{Host}" + (Port == 3389 ? "" : $":{Port}");

    public override string? WorkspaceOptions => Resolution.IsFit ? null : $"{Resolution.Width}x{Resolution.Height}";

    /// <summary>Restores a resolution saved by <see cref="WorkspaceOptions"/>.</summary>
    public void ApplyWorkspaceOptions(string? options) =>
        Resolution = Resolutions.FirstOrDefault(r => !r.IsFit && options == $"{r.Width}x{r.Height}") ?? Resolutions[0];

    public IReadOnlyList<ResolutionOption> Resolutions { get; } =
    [
        new("Pencereye sığdır", 0, 0),
        new("1920×1080", 1920, 1080),
        new("2560×1440 (Retina)", 2560, 1440),
    ];

    /// <summary>Applies on the next connect (FreeRDP fixes the desktop size per connection).</summary>
    [ObservableProperty]
    public partial ResolutionOption Resolution { get; set; }

    [ObservableProperty]
    public partial IRdpSession? Session { get; private set; }

    [ObservableProperty]
    public partial int DesktopWidth { get; private set; }

    [ObservableProperty]
    public partial int DesktopHeight { get; private set; }

    public string ConnectingText => $"{Title} masaüstüne bağlanılıyor…";

    /// <summary>"DOMAIN\user" and "user@domain" become (domain, user); plain names have no domain.</summary>
    internal static (string? Domain, string User) SplitDomain(string user)
    {
        var slash = user.IndexOf('\\', StringComparison.Ordinal);
        if (slash > 0) return (user[..slash], user[(slash + 1)..]);
        return (null, user);
    }

    /// <summary>The pane is laid out; <paramref name="width"/>×<paramref name="height"/> are physical pixels.</summary>
    public void Attach(int width, int height)
    {
        // Even widths, multiple of 4 for older servers; FreeRDP rejects tiny desktops.
        _fitWidth = Math.Max(640, width) & ~3;
        _fitHeight = Math.Max(480, height);
        if (State == SessionState.Waiting) _ = ConnectAsync();
    }

    private async Task ConnectAsync()
    {
        State = SessionState.Connecting;
        var (width, height) = Resolution.IsFit ? (_fitWidth, _fitHeight) : (Resolution.Width, Resolution.Height);
        FreeRdpSession session;
        try
        {
            session = new FreeRdpSession(_verifyCertificate);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
        {
            MarkClosed("RDP bu derlemede kullanılamıyor (FreeRDP bulunamadı).");
            return;
        }

        session.Disconnected += reason => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (Session == session) MarkClosed(reason); // not an earlier connection of this tab
        });
        try
        {
            var (w, h) = await session.ConnectAsync(new RdpConnectOptions(Host, Port, _user, _password, _domain, width, height), CancellationToken.None);
            if (_isDisposed)
            {
                session.Dispose(); // the tab was closed while connecting: do not leave a hidden session open on the server
                return;
            }
            DesktopWidth = w;
            DesktopHeight = h;
            Session = session;
            Meta = $"{w}×{h} · {session.Fingerprint[..Math.Min(17, session.Fingerprint.Length)]}…";
            State = SessionState.Connected;
        }
        catch (InvalidOperationException ex)
        {
            session.Dispose();
            MarkClosed(Friendly(ex.Message));
        }
    }

    /// <summary>FreeRDP's error strings are English; the common ones get Turkish text.</summary>
    private static string Friendly(string message) => message switch
    {
        _ when message.Contains("ERRCONNECT_LOGON_FAILURE", StringComparison.Ordinal)
            || message.Contains("ERRCONNECT_AUTHENTICATION_FAILED", StringComparison.Ordinal) => "Kimlik doğrulama başarısız (kullanıcı adı veya parola).",
        _ when message.Contains("ERRCONNECT_CONNECT_FAILED", StringComparison.Ordinal)
            || message.Contains("ERRCONNECT_DNS_NAME_NOT_FOUND", StringComparison.Ordinal) => "Sunucuya ulaşılamadı.",
        _ when message.Contains("ERRCONNECT_TLS_CONNECT_FAILED", StringComparison.Ordinal) => "TLS bağlantısı kurulamadı ya da sertifikaya güvenilmedi.",
        _ => $"RDP bağlantısı kurulamadı: {message}",
    };

    [RelayCommand]
    private void SendCtrlAltDel()
    {
        if (Session is not { } s) return;
        s.SendKey(0x1D, false, true);  // Ctrl
        s.SendKey(0x38, false, true);  // Alt
        s.SendKey(0x53, true, true);   // Delete (extended)
        s.SendKey(0x53, true, false);
        s.SendKey(0x38, false, false);
        s.SendKey(0x1D, false, false);
    }

    protected override async Task ReconnectCoreAsync()
    {
        DisposeSession();
        CloseReason = null;
        State = SessionState.Waiting;
        await ConnectAsync();
    }

    private void DisposeSession()
    {
        var session = Session;
        Session = null;
        session?.Dispose();
    }

    private bool _isDisposed;

    public override void Dispose()
    {
        _isDisposed = true;
        DisposeSession();
    }
}
