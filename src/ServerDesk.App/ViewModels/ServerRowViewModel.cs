using Avalonia.Media;
using ServerDesk.App.Presentation;
using ServerDesk.Core.Health;
using ServerDesk.Core.Inventory;

namespace ServerDesk.App.ViewModels;

/// <summary>One row in the server list and the data behind the selection panel.</summary>
public sealed class ServerRowViewModel
{
    public ServerRowViewModel(Server server, string groupPath, string tags, bool isAlternate, Func<Guid?, string?>? credentialName = null,
        HealthSample? health = null)
    {
        Health = health;
        _credentialName = credentialName ?? (_ => null);
        ArgumentNullException.ThrowIfNull(server);
        Server = server;
        GroupPath = groupPath;
        Tags = tags;
        IsAlternate = isAlternate;
        Environment = EnvironmentStyle.For(server.Environment);
    }

    private readonly Func<Guid?, string?> _credentialName;

    public Server Server { get; }

    public Guid Id => Server.Id;

    public string Name => Server.Name;

    public string Host => Server.Host;

    public bool IsFavorite => Server.IsFavorite;

    public EnvironmentStyle Environment { get; }

    public string Os => OsText.For(Server.Os);

    public string GroupPath { get; }

    public string GroupText => GroupPath.Length > 0 ? GroupPath : "Grupsuz";

    public string Tags { get; }

    public bool IsAlternate { get; }

    /// <summary>The latest health check, or null when the server has not been checked yet.</summary>
    public HealthSample? Health { get; }

    public string Cpu => Health?.Cpu is { } cpu ? $"%{cpu:0}" : "—";

    public IBrush StatusBrush => HealthStyle.StatusBrush(Health);

    public string StatusText => HealthStyle.StatusText(Health);

    public IReadOnlyList<HealthBar> HealthBars => HealthStyle.Bars(Health);

    /// <summary>Why metrics are missing, or when they were taken.</summary>
    public string HealthNote => Health switch
    {
        null => "Henüz kontrol edilmedi. Kasa açıkken 5 dakikada bir taranır.",
        { HasMetrics: true } => "Son kontrol " + HealthStyle.Ago(Health.At, DateTimeOffset.Now),
        _ => Health.Note ?? "",
    };

    public bool IsWindows => Server.Os == ServerOs.Windows;

    public ServerEndpoint? PrimaryEndpoint =>
        Server.Endpoints.FirstOrDefault(e => e.Protocol == (IsWindows ? EndpointProtocol.Rdp : EndpointProtocol.Ssh))
        ?? (Server.Endpoints.Count > 0 ? Server.Endpoints[0] : null);

    public string PrimaryLabel => PrimaryEndpoint?.Protocol switch
    {
        EndpointProtocol.Rdp => "RDP ile bağlan",
        EndpointProtocol.Ssh => "SSH Terminal",
        null => "Bağlantı tanımlı değil",
        var p => $"{OsText.ProtocolName(p.Value)} bağlantısı",
    };

    public string PrimaryIcon => PrimaryEndpoint?.Protocol == EndpointProtocol.Rdp ? "desktop_windows" : "terminal";

    public string Address => PrimaryEndpoint is { } e ? $"{Host}:{e.Port}" : Host;

    public bool HasDatabase => Server.Endpoints.Any(e => e.Protocol is EndpointProtocol.Mssql or EndpointProtocol.PostgreSql or EndpointProtocol.MySql);

    public IReadOnlyList<InfoPair> Info =>
    [
        new InfoPair("İşletim sistemi", Os),
        new InfoPair("Grup", GroupText),
        new InfoPair("Bağlantılar", Server.Endpoints.Count == 0 ? "—" : string.Join(", ", Server.Endpoints.Select(e => $"{OsText.ProtocolName(e.Protocol)} :{e.Port}"))),
        new InfoPair("Kimlik profili", PrimaryEndpoint?.CredentialId is { } id ? _credentialName(id) ?? "Kasada bulunamadı" : "Atanmamış"),
        new InfoPair("Etiketler", Tags.Length > 0 ? Tags : "—"),
    ];
}
