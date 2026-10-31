using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerDesk.App.Presentation;
using ServerDesk.App.Services;
using ServerDesk.Core.Inventory;

namespace ServerDesk.App.ViewModels;

/// <summary>
/// Pages whose features arrive in later phases. They follow the design's layout; real inventory
/// data is used where it exists, sample rows are marked "Önizleme" so nothing reads as live data.
/// </summary>
public abstract class PreviewPageViewModel : ObservableObject
{
    protected PreviewPageViewModel(string phase, IShellNavigator navigator)
    {
        Phase = phase;
        Navigator = navigator;
    }

    /// <summary>Phase that delivers the real feature, e.g. "F2".</summary>
    public string Phase { get; }

    protected IShellNavigator Navigator { get; }

    public string PreviewNote => $"Önizleme · gerçek işlev {Phase} fazında";

    protected void NotYet(string what) => Navigator.ShowToast($"{what} {Phase} fazında gelecek.");
}

public sealed record SegmentOption(string Key, string Label);

public sealed record Metric(string Label, string Value, string Summary, IBrush Color, Page Target);

public sealed record SampleRow(string Icon, string Name, string Size, string Modified);

public sealed record CommandSample(string Name, string Command, string Detail);

public sealed record DatabaseConnection(string Name, string Engine, string Host, IBrush EnvironmentColor, EnvironmentStyle Environment);

public sealed record ContainerRow(string Name, string Status, IBrush StatusColor, string Column3, string Column4, string Column5, string Column6);

public sealed record ServerOption(Guid Id, string Name, EnvironmentStyle Environment, string Host);

public sealed partial class DashboardViewModel : PreviewPageViewModel
{
    private readonly InventoryStore _store;

    private readonly Func<int> _openSessions;

    public DashboardViewModel(InventoryStore store, IShellNavigator navigator, Func<int>? openSessions = null) : base("F3", navigator)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _openSessions = openSessions ?? (() => 0);
        _store.Changed += (_, _) => Refresh();
    }

    public void Refresh() => OnPropertyChanged(nameof(Metrics));

    public IReadOnlyList<Metric> Metrics
    {
        get
        {
            var s = _store.Snapshot;
            return
            [
                new("Sunucular", s.Servers.Count.ToString(System.Globalization.CultureInfo.CurrentCulture),
                    $"{s.Groups.Count(g => g.ParentId is null)} ana grup · {s.Servers.Count(x => x.IsFavorite)} favori",
                    new SolidColorBrush(Color.Parse("#007AFF")), Page.Servers),
                new("Çevrimiçi", "—", "Sağlık izleme F3’te", new SolidColorBrush(Color.Parse("#34C759")), Page.Servers),
                new("Production", s.Servers.Count(x => x.Environment == ServerEnvironment.Production).ToString(System.Globalization.CultureInfo.CurrentCulture),
                    "Kritik komutlar onay ister", EnvironmentStyle.Production.Color, Page.Servers),
                new("Açık oturum", _openSessions().ToString(System.Globalization.CultureInfo.CurrentCulture), "SSH · RDP F2’de",
                    new SolidColorBrush(Color.Parse("#AF52DE")), Page.Terminal),
            ];
        }
    }

    [RelayCommand]
    private void Open(Metric? metric)
    {
        if (metric is not null && Navigator is ShellViewModel shell) shell.Go(metric.Target);
    }
}


public sealed partial class SftpViewModel : PreviewPageViewModel
{
    private readonly InventoryStore _store;

    public SftpViewModel(InventoryStore store, IShellNavigator navigator) : base("F3", navigator)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _store.Changed += (_, _) => Reload();
        Reload();
    }

    /// <summary>Real: servers that have an SSH endpoint.</summary>
    public ObservableCollection<ServerOption> Servers { get; } = [];

    [ObservableProperty]
    public partial ServerOption? SelectedServer { get; set; }

    public IReadOnlyList<SampleRow> LocalFiles { get; } =
    [
        new("draft", "nginx.conf", "4 KB", "Dün"),
        new("draft", "release-2026.10.31.tar.gz", "82,4 MB", "Bugün 09:02"),
        new("draft", "hotfix-1182.patch", "12 KB", "Bugün 11:40"),
        new("draft", "cert-bundle.pem", "6 KB", "21 Eki"),
    ];

    public IReadOnlyList<SampleRow> RemoteFiles { get; } =
    [
        new("folder", "current", "—", "Bugün 09:12"),
        new("folder", "releases", "—", "Bugün 09:12"),
        new("folder", "shared", "—", "12 Eki"),
        new("draft", "deploy.sh", "2,4 KB", "12 Eki"),
        new("draft", ".env.production", "1,1 KB", "28 Eki"),
    ];

    public IReadOnlyList<string> Crumbs { get; } = ["/var", "/www", "/app"];

    private void Reload()
    {
        var selected = SelectedServer?.Id;
        Servers.Clear();
        foreach (var s in _store.Snapshot.Servers.Where(s => s.Endpoints.Any(e => e.Protocol == EndpointProtocol.Ssh)).OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
            Servers.Add(new ServerOption(s.Id, s.Name, EnvironmentStyle.For(s.Environment), s.Host));
        SelectedServer = Servers.FirstOrDefault(s => s.Id == selected) ?? Servers.FirstOrDefault();
    }

    [RelayCommand]
    private void Transfer() => NotYet("Dosya aktarımı");
}

public sealed partial class DatabasesViewModel : PreviewPageViewModel
{
    private readonly InventoryStore _store;

    public DatabasesViewModel(InventoryStore store, IShellNavigator navigator) : base("F4", navigator)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _store.Changed += (_, _) => Reload();
        Reload();
    }

    /// <summary>Real: MSSQL / PostgreSQL / MySQL endpoints in the inventory.</summary>
    public ObservableCollection<DatabaseConnection> Connections { get; } = [];

    [ObservableProperty]
    public partial DatabaseConnection? SelectedConnection { get; set; }

    [ObservableProperty]
    public partial string Query { get; set; } = "SELECT 1;";

    [ObservableProperty]
    public partial bool IsReadOnly { get; set; } = true;

    private void Reload()
    {
        Connections.Clear();
        foreach (var s in _store.Snapshot.Servers.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
        foreach (var e in s.Endpoints.Where(e => e.Protocol is EndpointProtocol.Mssql or EndpointProtocol.PostgreSql or EndpointProtocol.MySql))
        {
            var env = EnvironmentStyle.For(s.Environment);
            Connections.Add(new DatabaseConnection(s.Name, OsText.ProtocolName(e.Protocol), $"{s.Host}:{e.Port}", env.Color, env));
        }
        SelectedConnection = Connections.FirstOrDefault();
    }

    [RelayCommand]
    private void Run() => NotYet("Sorgu çalıştırma");
}

public sealed partial class ContainersViewModel : PreviewPageViewModel
{
    public ContainersViewModel(IShellNavigator navigator) : base("F4", navigator)
    {
        Mode = Modes[0];
    }

    public IReadOnlyList<SegmentOption> Modes { get; } = [new("k8s", "Kubernetes"), new("docker", "Docker")];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsKubernetes), nameof(Rows), nameof(Headers))]
    public partial SegmentOption Mode { get; set; }

    public bool IsKubernetes => Mode.Key == "k8s";

    public IReadOnlyList<string> Contexts { get; } = ["prd-ist-01", "stg-ist-01", "dev-local"];

    public IReadOnlyList<string> Namespaces { get; } = ["payments", "checkout", "monitoring", "kube-system"];

    public IReadOnlyList<string> Headers => IsKubernetes
        ? ["Pod", "Durum", "Hazır", "Yeniden başlatma", "Yaş", "Node"]
        : ["Container", "Durum", "İmaj", "Portlar", "Çalışma", "ID"];

    private static readonly IBrush Running = new SolidColorBrush(Color.Parse("#34C759"));
    private static readonly IBrush Failing = new SolidColorBrush(Color.Parse("#FF3B30"));
    private static readonly IBrush Stopped = new SolidColorBrush(Color.Parse("#8E8E93"));

    public IReadOnlyList<ContainerRow> Rows => IsKubernetes
        ?
        [
            new("payments-api-7d9f8c6b5-x2k4p", "Running", Running, "1/1", "0", "3 gün", "node-2"),
            new("payments-api-7d9f8c6b5-p8w1z", "Running", Running, "1/1", "0", "3 gün", "node-4"),
            new("payments-worker-5c8f7d9b-qq81z", "Running", Running, "1/1", "1", "3 gün", "node-1"),
            new("fraud-scorer-6b7c9d8f4-m1n2b", "CrashLoopBackOff", Failing, "0/1", "17", "3 gün", "node-3"),
            new("ledger-sync-84d7c6f5b-r2t9k", "Running", Running, "1/1", "0", "6 gün", "node-2"),
        ]
        :
        [
            new("app", "Running", Running, "registry.local/shop-app:2026.10.31", "8080→8080", "14 gün", "8e4c1f2a9b0d"),
            new("nginx", "Running", Running, "nginx:1.27-alpine", "443→443", "14 gün", "2b7d90ce113a"),
            new("redis", "Running", Running, "redis:7.4", "6379", "14 gün", "f01aa6d4e2c9"),
            new("migrate", "Exited (0)", Stopped, "registry.local/shop-migrate:2026.10.31", "—", "14 gün", "5d01c7e8b3fa"),
        ];

    [RelayCommand]
    private void Act() => NotYet("Kubernetes ve Docker yönetimi");
}

public sealed partial class CommandsViewModel : PreviewPageViewModel
{
    public CommandsViewModel(IShellNavigator navigator) : base("F3", navigator)
    {
        Tab = Tabs[0];
    }

    public IReadOnlyList<SegmentOption> Tabs { get; } = [new("history", "Geçmiş"), new("favorites", "Favoriler"), new("templates", "Şablonlar")];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHistory), nameof(IsFavorites), nameof(IsTemplates))]
    public partial SegmentOption Tab { get; set; }

    public bool IsHistory => Tab.Key == "history";

    public bool IsFavorites => Tab.Key == "favorites";

    public bool IsTemplates => Tab.Key == "templates";

    public IReadOnlyList<CommandSample> Favorites { get; } =
    [
        new("Disk kullanımı", "df -h", ""),
        new("Nginx durumu", "systemctl status nginx", ""),
        new("Çalışan container’lar", "docker ps", ""),
        new("Bellek", "free -h", ""),
    ];

    public IReadOnlyList<CommandSample> Templates { get; } =
    [
        new("Servis logları", "journalctl -u ${servis} -n ${satir} --no-pager", "2 değişken"),
        new("Servisi yeniden başlat", "sudo systemctl restart ${servis}", "1 değişken"),
        new("Pod logları", "kubectl logs ${pod} -n ${ns} --tail=${satir}", "3 değişken"),
        new("Uzak sunucuya ping", "ping -c 4 ${host}", "1 değişken"),
    ];

    [RelayCommand]
    private void Run() => NotYet("Komut çalıştırma");
}
