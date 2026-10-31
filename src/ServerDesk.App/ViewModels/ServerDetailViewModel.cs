using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerDesk.App.Presentation;
using ServerDesk.App.Services;
using Avalonia.Media;
using ServerDesk.Core.Health;
using ServerDesk.Core.Inventory;

namespace ServerDesk.App.ViewModels;

/// <summary>A row of the Connections card; without an endpoint it opens SFTP or Docker over SSH (<see cref="Page"/>).</summary>
public sealed record EndpointRow(string Icon, string Label, string Detail, ServerEndpoint? Endpoint, Page Page = Page.Terminal);

/// <summary>Server detail page: header, connections, health, services and the record card.</summary>
public sealed partial class ServerDetailViewModel : ObservableObject
{
    private readonly InventoryStore _store;
    private readonly IShellNavigator _navigator;
    private readonly VaultService? _vault;
    private readonly HealthMonitor? _health;

    public ServerDetailViewModel(InventoryStore store, IShellNavigator navigator, Guid serverId, VaultService? vault = null, HealthMonitor? health = null)
    {
        _vault = vault;
        _health = health;
        if (health is not null) health.Changed += (_, _) => RefreshHealth();
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(navigator);
        _store = store;
        _navigator = navigator;
        ServerId = serverId;
        _store.Changed += (_, _) => Load();
        Load();
    }

    public Guid ServerId { get; }

    private HealthSample? Health => _health?.Latest(ServerId);

    public IBrush StatusBrush => HealthStyle.StatusBrush(Health);

    public string StatusText => HealthStyle.StatusText(Health);

    public IReadOnlyList<HealthBar> HealthBars => HealthStyle.Bars(Health);

    public IReadOnlyList<SparkBar> CpuHistory => HealthStyle.Spark(_health?.History(ServerId) ?? [], DateTimeOffset.Now);

    public bool HasCpuHistory => CpuHistory.Any(b => b.Height > 0);

    public string UptimeText => Health is { Uptime: { } up }
        ? $"Uptime {HealthStyle.Uptime(up)}" + (Health.Load1 is { } load ? $" · load {load.ToString("0.00", CultureInfo.InvariantCulture)}" : "")
        : "Uptime — · load —";

    public string HealthNote => Health switch
    {
        null => "Henüz kontrol edilmedi.",
        { HasMetrics: true } => $"Son kontrol {HealthStyle.Ago(Health.At, DateTimeOffset.Now)}" +
            (Health.DiskMount is { } mount ? $" · en dolu disk {mount}" : ""),
        _ => $"{HealthStyle.Ago(Health.At, DateTimeOffset.Now)}: {Health.Note}",
    };

    public bool IsChecking => _health?.IsChecking(ServerId) == true;

    private void RefreshHealth()
    {
        foreach (var name in new[] { nameof(StatusBrush), nameof(StatusText), nameof(HealthBars), nameof(CpuHistory), nameof(HasCpuHistory),
                     nameof(UptimeText), nameof(HealthNote), nameof(IsChecking) })
            OnPropertyChanged(name);
    }

    [RelayCommand]
    private async Task CheckHealthAsync()
    {
        if (_health is null || _store.Find(ServerId) is not { } server) return;
        if (await _health.CheckAsync(server) is null) _navigator.ShowToast("Kasa kilitli ya da kontrol zaten sürüyor.");
    }

    [ObservableProperty]
    public partial ServerRowViewModel? Row { get; private set; }

    public string OsIcon => Row?.IsWindows == true ? "desktop_windows" : "dns";

    public string FavoriteLabel => Row?.IsFavorite == true ? "Favoride" : "Favorilere ekle";

    public string Summary => Row is null ? "" : $"{Row.Host} · {Row.Os} · {Row.GroupText}";

    public IReadOnlyList<EndpointRow> Connections => Row is null ? [] : Row.Server.Endpoints.Select(e => e.Protocol switch
    {
        EndpointProtocol.Ssh => new EndpointRow("terminal", "SSH Terminal", $"Port {e.Port} · {Credential(e)}", e),
        EndpointProtocol.Rdp => new EndpointRow("desktop_windows", "Uzak Masaüstü (RDP)", $"Port {e.Port} · {Credential(e)}", e),
        var p => new EndpointRow("database", OsText.ProtocolName(p), $"Port {e.Port} · {Credential(e)}", e),
    }).Concat(Row.Server.Endpoints.Any(e => e.Protocol == EndpointProtocol.Ssh)
        ? [new EndpointRow("folder_open", "SFTP", "SSH bağlantısı üzerinden", null, Page.Sftp),
           new EndpointRow("deployed_code", "Docker", "Container'lar, SSH bağlantısı üzerinden", null, Page.Containers)]
        : []).ToList();

    public IReadOnlyList<InfoPair> Record => Row is null ? [] :
    [
        new InfoPair("IP / Host", Row.Host),
        new InfoPair("İşletim sistemi", Row.Os),
        new InfoPair("Ortam", Row.Environment.Name),
        new InfoPair("Grup", Row.GroupText),
        new InfoPair("Etiketler", Row.Tags.Length > 0 ? Row.Tags : "—"),
        new InfoPair("Notlar", Row.Server.Notes ?? "—"),
        new InfoPair("Eklendi", Row.Server.CreatedAt.ToLocalTime().ToString("d MMM yyyy HH:mm", CultureInfo.GetCultureInfo("tr-TR"))),
        new InfoPair("Güncellendi", Row.Server.UpdatedAt.ToLocalTime().ToString("d MMM yyyy HH:mm", CultureInfo.GetCultureInfo("tr-TR"))),
    ];

    private string Credential(ServerEndpoint endpoint) =>
        endpoint.CredentialId is null ? "kimlik atanmamış" : _vault?.DisplayName(endpoint.CredentialId) ?? "kasada bulunamadı";

    private void Load()
    {
        var server = _store.Find(ServerId);
        Row = server is null ? null : new ServerRowViewModel(server, _store.Search.GroupPath(server.GroupId),
            string.Join(", ", server.TagIds.Select(id => _store.Snapshot.Tags.FirstOrDefault(t => t.Id == id)?.Name).OfType<string>()),
            false);
        OnPropertyChanged(string.Empty);
    }

    [RelayCommand]
    private async Task ToggleFavoriteAsync() => await _store.ToggleFavoriteAsync(ServerId);

    [RelayCommand]
    private void Edit()
    {
        if (Row is not null) _navigator.OpenEditor(Row.Server);
    }

    [RelayCommand]
    private async Task ConnectAsync()
    {
        if (Row is not null) await _navigator.ConnectAsync(Row.Server, Row.PrimaryEndpoint);
    }

    [RelayCommand]
    private async Task OpenEndpointAsync(EndpointRow? row)
    {
        if (Row is null || row is null) return;
        if (row.Endpoint is not null)
            await _navigator.ConnectAsync(Row.Server, row.Endpoint);
        else if (row.Page == Page.Containers)
            _navigator.OpenDocker(Row.Server.Id);
        else
            _navigator.OpenSftp(Row.Server.Id);
    }

    public bool HasSsh => Row?.Server.Endpoints.Any(e => e.Protocol == EndpointProtocol.Ssh) == true;

    [RelayCommand]
    private void RunCommand()
    {
        if (Row is not null) _navigator.OpenCommands(Row.Server.Id, run: true);
    }

    [RelayCommand]
    private void ShowHistory()
    {
        if (Row is not null) _navigator.OpenCommands(Row.Server.Id, run: false);
    }
}
