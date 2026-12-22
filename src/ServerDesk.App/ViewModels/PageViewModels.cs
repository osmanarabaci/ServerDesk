using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerDesk.App.Presentation;
using ServerDesk.App.Services;
using ServerDesk.Core.Health;
using ServerDesk.Core.Inventory;

namespace ServerDesk.App.ViewModels;

public sealed record SegmentOption(string Key, string Label);

public sealed record Metric(string Label, string Value, string Summary, IBrush Color, Page Target);


/// <summary>A server that needs attention (design: attention rows).</summary>
/// <summary>A row of "Son bağlantılar": click opens the same kind of connection again.</summary>
public sealed record RecentItem(RecentConnection Connection, string Name, EnvironmentStyle Environment, string Icon, string Kind, string When)
{
    public Guid ServerId => Connection.ServerId;
}

public sealed record AttentionItem(Guid ServerId, string Name, EnvironmentStyle Environment, string Issue, IBrush IssueColor, string Detail);

/// <summary>Dashboard (design: metrics, "Dikkat gerektirenler", recent connections, workspaces).</summary>
public sealed partial class DashboardViewModel : ObservableObject
{
    private readonly InventoryStore _store;
    private readonly IShellNavigator _navigator;
    private readonly HealthMonitor _health;
    private readonly Func<int> _openSessions;
    private readonly RecentConnectionsService? _recent;

    public DashboardViewModel(InventoryStore store, IShellNavigator navigator, HealthMonitor health, Func<int>? openSessions = null,
        RecentConnectionsService? recent = null)
    {
        _recent = recent;
        if (recent is not null) recent.Changed += (_, _) => Refresh();
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(navigator);
        ArgumentNullException.ThrowIfNull(health);
        _store = store;
        _navigator = navigator;
        _health = health;
        _openSessions = openSessions ?? (() => 0);
        _store.Changed += (_, _) => Refresh();
        _health.Changed += (_, _) => Refresh();
    }

    public void Refresh()
    {
        OnPropertyChanged(nameof(Metrics));
        OnPropertyChanged(nameof(Attention));
        OnPropertyChanged(nameof(HasAttention));
        OnPropertyChanged(nameof(NoAttentionIcon));
        OnPropertyChanged(nameof(NoAttentionText));
        OnPropertyChanged(nameof(ScanText));
        OnPropertyChanged(nameof(IsScanning));
        OnPropertyChanged(nameof(Recent));
        OnPropertyChanged(nameof(HasRecent));
    }

    /// <summary>The last ten distinct connections (server and kind), newest first.</summary>
    public IReadOnlyList<RecentItem> Recent
    {
        get
        {
            if (_recent is null) return [];
            var now = DateTimeOffset.Now;
            return _recent.Latest(id => _store.Find(id) is not null, 10).Select(r =>
            {
                var server = _store.Find(r.ServerId)!;
                var endpoint = server.Endpoints.FirstOrDefault(e => e.Id == r.EndpointId);
                var (icon, kind) = r.Kind switch
                {
                    ConnectionKind.Ssh => ("terminal", "SSH"),
                    ConnectionKind.Rdp => ("desktop_windows", "RDP"),
                    ConnectionKind.Sftp => ("folder_open", "SFTP"),
                    ConnectionKind.Docker => ("deployed_code", "Docker"),
                    _ => ("database", endpoint is null ? "Veritabanı" : OsText.ProtocolName(endpoint.Protocol)),
                };
                return new RecentItem(r, server.Name, EnvironmentStyle.For(server.Environment), icon, kind, HealthStyle.Ago(r.At, now));
            }).ToList();
        }
    }

    public bool HasRecent => Recent.Count > 0;

    [RelayCommand]
    private Task OpenRecentAsync(RecentItem? item) => item is null ? Task.CompletedTask : _navigator.OpenRecentAsync(item.Connection);

    private static string Count(int value) => value.ToString(System.Globalization.CultureInfo.CurrentCulture);

    public IReadOnlyList<Metric> Metrics
    {
        get
        {
            var s = _store.Snapshot;
            var latest = s.Servers.Select(x => _health.Latest(x.Id)).OfType<HealthSample>().ToList();
            var online = latest.Count(h => h.Status is HealthStatus.Online or HealthStatus.Warning);
            var warning = latest.Count(h => h.Status == HealthStatus.Warning);
            var unreachable = latest.Count(h => h.Status == HealthStatus.Unreachable);
            return
            [
                new("Sunucular", Count(s.Servers.Count),
                    $"{s.Groups.Count(g => g.ParentId is null)} ana grup · {s.Servers.Count(x => x.IsFavorite)} favori",
                    new SolidColorBrush(Color.Parse("#007AFF")), Page.Servers),
                new("Çevrimiçi", latest.Count == 0 ? "—" : Count(online),
                    latest.Count == 0 ? "Henüz tarama yok" : $"{warning} eşik aşıldı · {unreachable} erişilemiyor",
                    new SolidColorBrush(Color.Parse("#34C759")), Page.Servers),
                new("Production", Count(s.Servers.Count(x => x.Environment == ServerEnvironment.Production)),
                    "Kritik komutlar onay ister", EnvironmentStyle.Production.Color, Page.Servers),
                new("Açık oturum", Count(_openSessions()), "SSH ve RDP oturumları",
                    new SolidColorBrush(Color.Parse("#AF52DE")), Page.Terminal),
            ];
        }
    }

    /// <summary>Unreachable servers first, then exceeded thresholds; Production before the rest.</summary>
    public IReadOnlyList<AttentionItem> Attention =>
        _store.Snapshot.Servers
            .Select(server => (server, sample: _health.Latest(server.Id)))
            .Where(x => x.sample is not null && HealthRules.Issue(x.sample) is not null)
            .OrderByDescending(x => x.sample!.Status == HealthStatus.Unreachable)
            .ThenByDescending(x => x.server.Environment == ServerEnvironment.Production)
            .ThenBy(x => x.server.Name, StringComparer.CurrentCultureIgnoreCase)
            .Take(12)
            .Select(x => new AttentionItem(x.server.Id, x.server.Name, EnvironmentStyle.For(x.server.Environment), HealthRules.Issue(x.sample!)!,
                HealthStyle.StatusBrush(x.sample), HealthStyle.Ago(x.sample!.At, DateTimeOffset.Now)))
            .ToList();

    public bool HasAttention => Attention.Count > 0;

    /// <summary>"All fine" may only be said about servers that were checked.</summary>
    private bool HasSamples => _store.Snapshot.Servers.Any(s => _health.Latest(s.Id) is not null);

    public string NoAttentionIcon => HasSamples ? "check_circle" : "history";

    public string NoAttentionText => _store.Snapshot.Servers.Count == 0
        ? "Sunucu ekleyince sağlık durumu burada izlenir."
        : HasSamples
            ? "Eşik aşan ya da erişilemeyen sunucu yok. CPU %85, RAM %90, disk %90 üstü burada listelenir."
            : "Sunucular henüz kontrol edilmedi. Yenile düğmesi taramayı şimdi başlatır.";

    public bool IsScanning => _health.IsScanning;

    public string ScanText => _health.IsScanning
        ? $"Taranıyor · {HealthMonitor.Parallelism} eşzamanlı kontrol"
        : _health.LastScanAt is { } at ? $"Son tarama {HealthStyle.Ago(at, DateTimeOffset.Now)} · {HealthMonitor.Parallelism} eşzamanlı kontrol" : "Henüz tarama yok";

    [RelayCommand]
    private Task ScanNowAsync() => _health.ScanAllAsync();

    [RelayCommand]
    private void OpenAttention(AttentionItem? item)
    {
        if (item is not null) _navigator.OpenDetail(item.ServerId);
    }

    [RelayCommand]
    private void Open(Metric? metric)
    {
        if (metric is not null && _navigator is ShellViewModel shell) shell.Go(metric.Target);
    }
}

/// <summary>Containers page: Kubernetes (local kubeconfig) and Docker (over SSH).</summary>
public sealed partial class ContainersViewModel : ObservableObject
{
    private bool _kubernetesLoaded;

    public ContainersViewModel(DockerViewModel docker, KubernetesViewModel kubernetes)
    {
        ArgumentNullException.ThrowIfNull(docker);
        ArgumentNullException.ThrowIfNull(kubernetes);
        Docker = docker;
        Kubernetes = kubernetes;
        Mode = Modes[1];
    }

    public DockerViewModel Docker { get; }

    public KubernetesViewModel Kubernetes { get; }

    public IReadOnlyList<SegmentOption> Modes { get; } = [new("k8s", "Kubernetes"), new("docker", "Docker")];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsKubernetes), nameof(IsDocker))]
    public partial SegmentOption Mode { get; set; }

    public bool IsKubernetes => Mode.Key == "k8s";

    public bool IsDocker => !IsKubernetes;

    /// <summary>The kubeconfig is read (and the current context contacted) only once the tab is opened.</summary>
    partial void OnModeChanged(SegmentOption value)
    {
        if (value.Key != "k8s" || _kubernetesLoaded) return;
        _kubernetesLoaded = true;
        _ = Kubernetes.LoadAsync();
    }
}
