using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerDesk.App.Presentation;
using ServerDesk.App.Services;
using ServerDesk.Core.Commands;
using ServerDesk.Core.Inventory;
using ServerDesk.Infrastructure.Containers;

namespace ServerDesk.App.ViewModels;

public sealed record KubeContextItem(KubeContext Context)
{
    public string Name => Context.Name;
}

public sealed record KubePodRow(KubePod Pod, IBrush StatusColor)
{
    public string Name => Pod.Name;

    public string Status => Pod.Status;

    public string Ready => Pod.Ready;

    public string Restarts => Pod.Restarts.ToString(CultureInfo.InvariantCulture);

    public string Node => Pod.Node;

    /// <summary>"3 gün", "5 sa", "12 dk" (kubectl AGE).</summary>
    public string Age
    {
        get
        {
            if (Pod.Created is not { } created) return "—";
            var age = DateTimeOffset.UtcNow - created;
            return age.TotalDays >= 1 ? $"{(int)age.TotalDays} gün" : age.TotalHours >= 1 ? $"{(int)age.TotalHours} sa" : $"{Math.Max(0, (int)age.TotalMinutes)} dk";
        }
    }
}

public sealed record EnvironmentChoice(ServerEnvironment Value, EnvironmentStyle Style)
{
    public string Name => Style.Name;
}

/// <summary>
/// Kubernetes tab of the Containers page (design: ct, k8s mode): contexts from the local kubeconfig,
/// namespaces, pods, logs, describe, a pod terminal, pod delete, rollout restart and scaling.
/// Contexts are not inventory servers, so their environment comes from the name (prd/prod/production)
/// unless the user picks one. Changing actions ask first; on Production the context name is typed.
/// </summary>
public sealed partial class KubernetesViewModel : ObservableObject
{
    private const int MaxLogChars = 512 * 1024;
    private static readonly IBrush Green = new SolidColorBrush(Color.Parse("#34C759"));
    private static readonly IBrush Red = new SolidColorBrush(Color.Parse("#FF3B30"));
    private static readonly IBrush Orange = new SolidColorBrush(Color.Parse("#FF9F0A"));
    private static readonly IBrush Gray = new SolidColorBrush(Color.Parse("#8E8E93"));

    private readonly ISshHost _host;
    private readonly CommandStore _commands;
    private readonly IKubeContextRepository _environments;
    private readonly StringBuilder _logs = new();
    private readonly DispatcherTimer _logFlush = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private IReadOnlyDictionary<string, ServerEnvironment> _chosen = new Dictionary<string, ServerEnvironment>();
    private KubeCluster? _cluster;
    private CancellationTokenSource? _follow;
    private bool _quiet;

    public KubernetesViewModel(ISshHost host, CommandStore commands, IKubeContextRepository environments)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentNullException.ThrowIfNull(environments);
        _host = host;
        _commands = commands;
        _environments = environments;
        _logFlush.Tick += (_, _) => FlushLogs();
        Environments = EnvironmentStyle.Ordered.Select(e => new EnvironmentChoice(e, EnvironmentStyle.For(e))).ToList();
    }

    public ObservableCollection<KubeContextItem> Contexts { get; } = [];

    public bool HasContexts => Contexts.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasContext))]
    public partial KubeContextItem? SelectedContext { get; set; }

    public bool HasContext => SelectedContext is not null;

    public IReadOnlyList<EnvironmentChoice> Environments { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProduction))]
    public partial EnvironmentChoice? Environment { get; set; }

    public bool IsProduction => Environment?.Value == ServerEnvironment.Production;

    public ObservableCollection<string> Namespaces { get; } = [];

    [ObservableProperty]
    public partial string? SelectedNamespace { get; set; }

    [ObservableProperty]
    public partial bool IsConnected { get; private set; }

    [ObservableProperty]
    public partial string StatusText { get; private set; } = "";

    public ObservableCollection<KubePodRow> Pods { get; } = [];

    public string CountText => $"{Pods.Count} pod";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(HasContainers))]
    public partial KubePodRow? SelectedPod { get; set; }

    public bool HasSelection => SelectedPod is not null;

    public bool HasContainers => SelectedPod?.Pod.Containers.Count > 1;

    public ObservableCollection<string> Containers { get; } = [];

    [ObservableProperty]
    public partial string? SelectedContainer { get; set; }

    /// <summary>The selected pod's Deployment (for rollout restart and scaling), when it has one.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDeployment))]
    public partial string? Deployment { get; private set; }

    public bool HasDeployment => Deployment is not null;

    public IReadOnlyList<SegmentOption> Tabs { get; } = [new("logs", "Loglar"), new("details", "Ayrıntı")];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLogs))]
    public partial SegmentOption Tab { get; set; } = new("logs", "Loglar");

    public bool IsLogs => Tab.Key == "logs";

    [ObservableProperty]
    public partial string Logs { get; private set; } = "";

    [ObservableProperty]
    public partial bool FollowLogs { get; set; }

    public ObservableCollection<InfoPair> Details { get; } = [];

    [ObservableProperty]
    public partial bool IsBusy { get; private set; }

    /// <summary>Reads the kubeconfig and the saved context environments; picks the current context.</summary>
    public async Task LoadAsync()
    {
        try
        {
            _chosen = await _environments.LoadAsync();
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            _chosen = new Dictionary<string, ServerEnvironment>();
        }
        var (contexts, current) = await Task.Run(KubeCluster.LoadContexts);
        var selected = SelectedContext?.Name ?? current;
        Contexts.Clear();
        foreach (var c in contexts.OrderBy(c => c.Name, StringComparer.Ordinal)) Contexts.Add(new KubeContextItem(c));
        OnPropertyChanged(nameof(HasContexts));
        StatusText = Contexts.Count == 0 ? "Kubeconfig bulunamadı (~/.kube/config ya da KUBECONFIG)." : "Bir context seçin";
        if (SelectedContext is null && Contexts.FirstOrDefault(c => c.Name == selected) is { } item) SelectedContext = item;
    }

    private ServerEnvironment EnvironmentOf(string context) =>
        _chosen.TryGetValue(context, out var chosen) ? chosen : KubeContexts.Guess(context);

    partial void OnSelectedContextChanged(KubeContextItem? value)
    {
        _quiet = true;
        Environment = value is null ? null : Environments.First(e => e.Value == EnvironmentOf(value.Name));
        _quiet = false;
        _ = ConnectAsync();
    }

    partial void OnEnvironmentChanged(EnvironmentChoice? value)
    {
        if (_quiet || value is null || SelectedContext is not { } context) return;
        _ = SaveEnvironmentAsync(context.Name, value.Value);
    }

    private async Task SaveEnvironmentAsync(string context, ServerEnvironment environment)
    {
        try
        {
            await _environments.SaveAsync(context, environment);
            _chosen = new Dictionary<string, ServerEnvironment>(_chosen, StringComparer.Ordinal) { [context] = environment };
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            _host.ShowToast($"Ortam kaydedilemedi: {ex.Message}");
        }
    }

    partial void OnSelectedNamespaceChanged(string? value)
    {
        if (!_quiet) _ = RefreshAsync();
    }

    partial void OnSelectedPodChanged(KubePodRow? value)
    {
        StopFollowing();
        _quiet = true;
        Containers.Clear();
        foreach (var c in value?.Pod.Containers ?? []) Containers.Add(c);
        SelectedContainer = Containers.FirstOrDefault();
        _quiet = false;
        Deployment = null;
        _ = LoadSelectionAsync();
    }

    partial void OnSelectedContainerChanged(string? value)
    {
        if (!_quiet) _ = LoadSelectionAsync();
    }

    partial void OnTabChanged(SegmentOption value) => _ = LoadSelectionAsync();

    partial void OnFollowLogsChanged(bool value)
    {
        if (value) _ = StartFollowingAsync();
        else StopFollowing();
    }

    [RelayCommand]
    private Task ReconnectAsync() => ConnectAsync();

    private async Task ConnectAsync()
    {
        Disconnect(keepContext: true);
        if (SelectedContext is not { } item) return;
        StatusText = $"{item.Name} bağlanıyor…";
        KubeCluster? connecting = null;
        try
        {
            var cluster = connecting = KubeCluster.Connect(item.Context);
            var version = await Task.Run(() => cluster.ServerVersionAsync(CancellationToken.None));
            var namespaces = await Task.Run(() => cluster.NamespacesAsync(CancellationToken.None));
            if (SelectedContext != item)
            {
                cluster.Dispose();
                return;
            }
            connecting = null;
            _cluster = cluster;
            IsConnected = true;
            StatusText = $"Kubernetes {version} · {item.Context.Cluster}";
            _quiet = true;
            Namespaces.Clear();
            foreach (var ns in namespaces) Namespaces.Add(ns);
            SelectedNamespace = Namespaces.FirstOrDefault(n => n == (item.Context.Namespace ?? "default")) ?? Namespaces.FirstOrDefault();
            _quiet = false;
            await RefreshAsync();
        }
        catch (KubeException ex)
        {
            connecting?.Dispose();
            if (SelectedContext == item) StatusText = ex.Message;
        }
    }

    /// <summary>Drops the connection (vault locked).</summary>
    public void Disconnect() => Disconnect(keepContext: false);

    private void Disconnect(bool keepContext)
    {
        StopFollowing();
        _cluster?.Dispose();
        _cluster = null;
        IsConnected = false;
        Pods.Clear();
        OnPropertyChanged(nameof(CountText));
        _quiet = true;
        Namespaces.Clear();
        SelectedNamespace = null;
        if (!keepContext) SelectedContext = null;
        _quiet = false;
        SelectedPod = null;
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (_cluster is not { } cluster || SelectedNamespace is not { } ns) return;
        try
        {
            var selected = SelectedPod?.Name;
            var pods = await Task.Run(() => cluster.PodsAsync(ns, CancellationToken.None));
            if (_cluster != cluster || SelectedNamespace != ns) return;
            Pods.Clear();
            foreach (var p in pods)
                Pods.Add(new KubePodRow(p, p.IsFailing ? Red : p.IsRunning ? Green : p.Status is "Pending" or "ContainerCreating" or "Terminating" ? Orange : Gray));
            OnPropertyChanged(nameof(CountText));
            SelectedPod = Pods.FirstOrDefault(p => p.Name == selected);
        }
        catch (KubeException ex)
        {
            StatusText = ex.Message;
        }
    }

    private async Task LoadSelectionAsync()
    {
        Details.Clear();
        if (_cluster is not { } cluster || SelectedPod is not { } row || SelectedNamespace is not { } ns) return;
        try
        {
            Deployment ??= await Task.Run(() => cluster.DeploymentOfAsync(ns, row.Name, CancellationToken.None));
            if (IsLogs)
            {
                var text = await Task.Run(() => cluster.LogsAsync(ns, row.Name, SelectedContainer, 500, CancellationToken.None));
                if (SelectedPod != row) return;
                lock (_logs)
                {
                    _logs.Clear();
                    _logs.Append(text);
                }
                FlushLogs();
                if (FollowLogs) await StartFollowingAsync();
            }
            else
            {
                var details = await Task.Run(() => cluster.DescribeAsync(ns, row.Name, CancellationToken.None));
                if (SelectedPod != row) return;
                foreach (var (key, value) in details) Details.Add(new InfoPair(key, value));
            }
        }
        catch (KubeException ex)
        {
            Logs = ex.Message;
        }
    }

    private async Task StartFollowingAsync()
    {
        StopFollowing();
        if (_cluster is not { } cluster || SelectedPod is not { } row || SelectedNamespace is not { } ns || !IsLogs) return;
        var cancel = new CancellationTokenSource();
        _follow = cancel;
        _logFlush.Start();
        try
        {
            await Task.Run(() => cluster.FollowLogsAsync(ns, row.Name, SelectedContainer, AppendLog, cancel.Token), CancellationToken.None);
        }
        catch (KubeException ex)
        {
            AppendLog("\n" + ex.Message + "\n");
        }
    }

    private void StopFollowing()
    {
        _follow?.Cancel();
        _follow = null;
        _logFlush.Stop();
    }

    private void AppendLog(string text)
    {
        lock (_logs)
        {
            _logs.Append(text);
            if (_logs.Length > MaxLogChars) _logs.Remove(0, _logs.Length - MaxLogChars);
        }
    }

    private void FlushLogs()
    {
        lock (_logs) Logs = _logs.ToString();
    }

    private string Kubectl(string args) => $"kubectl --context {CommandTemplate.Quote(SelectedContext!.Name)} -n {CommandTemplate.Quote(SelectedNamespace!)} {args}";

    /// <summary>Asks before a changing action: the context name on Production, a plain confirmation elsewhere.</summary>
    private Task<bool> ConfirmAsync(string title, string command, string cta)
    {
        var context = SelectedContext!.Name;
        return _host.PromptAsync(new CriticalConfirmViewModel(context, IsProduction ? "Production’da " + title : title, command, cta,
            requireTyping: IsProduction, lead: IsProduction
                ? $"{context} bir Production context’i. Devam etmeden önce onayınız gerekiyor."
                : $"Context: {context}. Hizmet kısa süre kesintiye uğrayabilir."));
    }

    [RelayCommand]
    private async Task DeletePodAsync()
    {
        if (_cluster is not { } cluster || SelectedPod is not { } row || SelectedNamespace is not { } ns) return;
        var command = Kubectl($"delete pod {CommandTemplate.Quote(row.Name)}");
        var note = HasDeployment ? $"\n\n“{Deployment}” deployment’ı yerine yeni bir pod başlatır." : "\n\nBu pod bir deployment’a bağlı değil; yeniden oluşturulmayabilir.";
        if (!await ConfirmAsync($"“{row.Name}” podu silinsin mi?", command + note, "Sil")) return;
        await RunAsync(command, () => cluster.DeletePodAsync(ns, row.Name, CancellationToken.None), $"{row.Name} silindi");
    }

    [RelayCommand]
    private async Task RolloutRestartAsync()
    {
        if (_cluster is not { } cluster || Deployment is not { } deployment || SelectedNamespace is not { } ns) return;
        var command = Kubectl($"rollout restart deployment/{CommandTemplate.Quote(deployment)}");
        if (!await ConfirmAsync($"“{deployment}” yeniden başlatılsın mı?", command + "\n\nPodlar sırayla yenilenir.", "Yeniden başlat")) return;
        await RunAsync(command, () => cluster.RolloutRestartAsync(ns, deployment, CancellationToken.None), $"{deployment} yeniden başlatılıyor");
    }

    [RelayCommand]
    private async Task ScaleAsync()
    {
        if (_cluster is not { } cluster || Deployment is not { } deployment || SelectedNamespace is not { } ns) return;
        int current;
        try
        {
            current = await Task.Run(() => cluster.ReplicasAsync(ns, deployment, CancellationToken.None));
        }
        catch (KubeException ex)
        {
            _host.ShowToast(ex.Message);
            return;
        }
        var answer = await _host.PromptAsync(new NamePromptViewModel($"“{deployment}” replika sayısı (şu an {current})", "Devam",
            current.ToString(CultureInfo.InvariantCulture),
            text => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 0 and <= 100
                ? n == current ? "Şu anki değerden farklı bir sayı yazın." : null
                : "0 ile 100 arasında bir sayı yazın."));
        if (answer is null) return;
        var replicas = int.Parse(answer, CultureInfo.InvariantCulture);
        var command = Kubectl($"scale deployment/{CommandTemplate.Quote(deployment)} --replicas={answer}");
        var note = replicas == 0 ? "\n\n0 replika: deployment’ın tüm podları durur." : "";
        if (!await ConfirmAsync($"“{deployment}” {current} → {replicas} replika?", command + note, "Ölçekle")) return;
        await RunAsync(command, () => cluster.ScaleAsync(ns, deployment, replicas, CancellationToken.None), $"{deployment}: {replicas} replika");
    }

    private async Task RunAsync(string command, Func<Task> work, string done)
    {
        IsBusy = true;
        int? exit = 0;
        try
        {
            await Task.Run(work);
            _host.ShowToast(done);
        }
        catch (KubeException ex)
        {
            exit = 1;
            _host.ShowToast(ex.Message);
        }
        finally
        {
            IsBusy = false;
        }

        try
        {
            await _commands.AddHistoryAsync(new CommandHistoryEntry(0, null, SelectedContext?.Name ?? "", command, CommandSource.CommandCenter, exit,
                IsProduction, DateTimeOffset.Now));
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            // History is a convenience.
        }
        await RefreshAsync();
    }

    [RelayCommand]
    private void OpenTerminal()
    {
        if (_cluster is not { } cluster || SelectedPod is not { } row || SelectedNamespace is not { } ns || SelectedContext is not { } context) return;
        var container = SelectedContainer;
        var session = TerminalSessionViewModel.ForPod($"{row.Name} · {context.Name}", Environment?.Value ?? ServerEnvironment.Unspecified,
            context.Name, Kubectl($"exec -it {CommandTemplate.Quote(row.Name)}" + (container is null ? "" : $" -c {CommandTemplate.Quote(container)}") + " -- sh"),
            () => new KubeExecSession(cluster, ns, row.Name, container));
        _host.OpenSession(session);
    }
}
