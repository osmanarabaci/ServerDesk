using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerDesk.Core.Inventory;

namespace ServerDesk.App.ViewModels;

/// <summary>
/// Quick Connect sheet (design: qcOpen). Connecting arrives with sessions in F2; saving the target to
/// the inventory works now and opens the server sheet prefilled.
/// </summary>
public sealed partial class QuickConnectViewModel : ObservableObject
{
    private readonly Action<Server> _saveToInventory;
    private readonly Action<string> _toast;
    private readonly Action _close;

    public QuickConnectViewModel(Action<Server> saveToInventory, Action<string> toast, Action close,
        IReadOnlyList<CredentialOption>? profiles = null, Func<Guid, string?>? profileUser = null,
        Func<Server, string?, Task>? connect = null)
    {
        _connect = connect;
        Profiles = profiles ?? [];
        _profileUser = profileUser ?? (_ => null);
        _saveToInventory = saveToInventory;
        _toast = toast;
        _close = close;
        Protocol = Protocols[0];
    }

    private readonly Func<Guid, string?> _profileUser;
    private readonly Func<Server, string?, Task>? _connect;

    public IReadOnlyList<SegmentOption> Protocols { get; } = [new("ssh", "SSH"), new("rdp", "RDP")];

    /// <summary>Recently opened saved connections; one click opens them again.</summary>
    public IReadOnlyList<RecentItem> Recent { get; init; } = [];

    public bool HasRecent => Recent.Count > 0;

    public Action<RecentItem>? OpenRecent { get; init; }

    [RelayCommand]
    private void OpenRecentItem(RecentItem? item)
    {
        if (item is not null) OpenRecent?.Invoke(item);
    }

    public IReadOnlyList<CredentialOption> Profiles { get; }

    public bool HasProfiles => Profiles.Count > 0;

    [ObservableProperty]
    public partial CredentialOption? Profile { get; set; }

    /// <summary>Picking a profile fills an empty user field with its username.</summary>
    partial void OnProfileChanged(CredentialOption? value)
    {
        if (value?.Id is { } id && User.Length == 0 && _profileUser(id) is { } user) User = user;
    }

    [ObservableProperty]
    public partial SegmentOption Protocol { get; set; }

    [ObservableProperty]
    public partial string Host { get; set; } = "";

    [ObservableProperty]
    public partial string Port { get; set; } = "22";

    [ObservableProperty]
    public partial string User { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string Error { get; set; } = "";

    public bool HasError => Error.Length > 0;

    private EndpointProtocol EndpointProtocol => Protocol.Key == "rdp" ? EndpointProtocol.Rdp : EndpointProtocol.Ssh;

    /// <summary>Port follows the protocol while it still holds the other protocol's default.</summary>
    partial void OnProtocolChanged(SegmentOption oldValue, SegmentOption newValue)
    {
        if (oldValue is null) return;
        var oldDefault = EndpointDefaults.Port(oldValue.Key == "rdp" ? EndpointProtocol.Rdp : EndpointProtocol.Ssh);
        if (Port == oldDefault.ToString(CultureInfo.InvariantCulture))
            Port = EndpointDefaults.Port(EndpointProtocol).ToString(CultureInfo.InvariantCulture);
    }

    private bool TryTarget(out int port)
    {
        port = 0;
        if (string.IsNullOrWhiteSpace(Host) || Host.Trim().Contains(' ', StringComparison.Ordinal))
        {
            Error = "Host veya IP girin.";
            return false;
        }
        if (!int.TryParse(Port, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535)
        {
            Error = "Port 1–65535 arasında olmalı.";
            return false;
        }
        Error = "";
        return true;
    }

    /// <summary>An unsaved server for this target (Guid.Empty: not in the inventory).</summary>
    private Server TargetServer(int port)
    {
        var host = Host.Trim();
        var now = DateTimeOffset.Now;
        return new Server(Guid.Empty, host, host, ServerEnvironment.Unspecified,
            EndpointProtocol == EndpointProtocol.Rdp ? ServerOs.Windows : ServerOs.Linux, null, false, null, [],
            [new ServerEndpoint(Guid.NewGuid(), EndpointProtocol, port, Profile?.Id, null)], now, now);
    }

    [RelayCommand]
    private async Task ConnectAsync()
    {
        if (!TryTarget(out var port)) return;
        if (_connect is null)
        {
            _toast("Bağlantı şu an kullanılamıyor.");
            return;
        }
        await _connect(TargetServer(port), string.IsNullOrWhiteSpace(User) ? null : User.Trim());
    }

    [RelayCommand]
    private void SaveToInventory()
    {
        if (!TryTarget(out var port)) return;
        _saveToInventory(TargetServer(port) with { Name = "" });
    }

    [RelayCommand]
    private void Cancel() => _close();
}
