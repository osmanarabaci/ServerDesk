using System.Collections.ObjectModel;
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
using ServerDesk.Infrastructure.Ssh;

namespace ServerDesk.App.ViewModels;

public sealed record DockerRow(DockerContainer Container, IBrush StatusColor)
{
    public string Name => Container.Name;

    public string Status => Container.Status;

    public string Image => Container.Image;

    public string Ports => Container.Ports.Length > 0 ? Container.Ports : "—";

    public string RunningFor => Container.RunningFor;

    public string ShortId => Container.ShortId;
}

/// <summary>
/// Docker tab of the Containers page (design: ct, docker mode): containers of one server over SSH,
/// logs, details and start/stop/restart/remove. Stopping, restarting and removing ask first; on
/// Production the server name must be typed. Actions are recorded in the Command Center history.
/// </summary>
public sealed partial class DockerViewModel : ObservableObject
{
    /// <summary>A connection was established: server and endpoint ids (recent connections).</summary>
    public event Action<Guid, Guid>? Opened;

    private const int MaxLogChars = 512 * 1024;
    private static readonly IBrush Green = new SolidColorBrush(Color.Parse("#34C759"));
    private static readonly IBrush Red = new SolidColorBrush(Color.Parse("#FF3B30"));
    private static readonly IBrush Orange = new SolidColorBrush(Color.Parse("#FF9F0A"));
    private static readonly IBrush Gray = new SolidColorBrush(Color.Parse("#8E8E93"));

    private readonly InventoryStore _store;
    private readonly ISshHost _host;
    private readonly CommandStore _commands;
    private readonly StringBuilder _logs = new();
    private readonly DispatcherTimer _logFlush = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private DockerHost? _docker;
    private CancellationTokenSource? _follow;
    private bool _quietSelection;

    public DockerViewModel(InventoryStore store, ISshHost host, CommandStore commands)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(commands);
        _store = store;
        _host = host;
        _commands = commands;
        _logFlush.Tick += (_, _) => FlushLogs();
        _store.Changed += (_, _) => ReloadTargets();
        ReloadTargets();
    }

    public ObservableCollection<CommandTarget> Targets { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProduction), nameof(HasTarget))]
    public partial CommandTarget? SelectedTarget { get; set; }

    public bool HasTarget => SelectedTarget is not null;

    public bool IsProduction => SelectedTarget?.IsProduction == true;

    [ObservableProperty]
    public partial bool IsConnected { get; private set; }

    [ObservableProperty]
    public partial string StatusText { get; private set; } = "Bir sunucu seçin";

    /// <summary>The last connect was refused for lack of Docker rights; the user can fix it in a terminal.</summary>
    [ObservableProperty]
    public partial bool CanFixPermission { get; private set; }

    public ObservableCollection<DockerRow> Containers { get; } = [];

    public string CountText => $"{Containers.Count} container";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(CanStart), nameof(CanStop))]
    public partial DockerRow? SelectedContainer { get; set; }

    public bool HasSelection => SelectedContainer is not null;

    public bool CanStart => SelectedContainer?.Container.IsRunning == false;

    public bool CanStop => SelectedContainer?.Container.IsRunning == true;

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

    private void ReloadTargets()
    {
        var selected = SelectedTarget?.Server.Id;
        Targets.Clear();
        foreach (var server in _store.Snapshot.Servers.Where(s => s.Endpoints.Any(e => e.Protocol == EndpointProtocol.Ssh))
                     .OrderByDescending(s => s.IsFavorite).ThenBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase))
            Targets.Add(new CommandTarget(server, server.Endpoints.First(e => e.Protocol == EndpointProtocol.Ssh), EnvironmentStyle.For(server.Environment)));
        var match = Targets.FirstOrDefault(t => t.Server.Id == selected);
        if (match is null && selected is not null) Disconnect();
        _quietSelection = true;
        SelectedTarget = match;
        _quietSelection = false;
    }

    partial void OnSelectedTargetChanged(CommandTarget? value)
    {
        if (!_quietSelection) _ = ConnectAsync();
    }

    partial void OnSelectedContainerChanged(DockerRow? value)
    {
        StopFollowing();
        _ = LoadSelectionAsync();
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
        Disconnect(keepTarget: true);
        CanFixPermission = false;
        if (SelectedTarget is not { } target) return;
        StatusText = $"{target.Server.Name} bağlanıyor…";
        if (await _host.ResolveSshLoginAsync(target.Server, target.Endpoint) is not { } login)
        {
            if (SelectedTarget == target) StatusText = "Bağlantı iptal edildi";
            return;
        }
        try
        {
            var docker = await Task.Run(() => DockerHost.ConnectAsync(login.Target, login.Auth, _host.VerifyHostKeyAsync, CancellationToken.None));
            if (SelectedTarget != target)
            {
                docker.Dispose();
                return;
            }
            _docker = docker;
            IsConnected = true;
            Opened?.Invoke(target.Server.Id, target.Endpoint.Id);
            StatusText = $"Docker {docker.ServerVersion} · {login.Target.Username}@{login.Target.Host}" + (docker.UsesSudo ? " · sudo ile" : "");
            await RefreshAsync();
        }
        catch (Exception ex) when (ex is DockerException or SshSessionException)
        {
            if (SelectedTarget != target) return;
            StatusText = ex.Message;
            CanFixPermission = ex is DockerException { PermissionDenied: true };
        }
    }

    /// <summary>
    /// Opens a terminal on the server that adds the login to the docker group. sudo asks for the
    /// password inside that terminal, so it goes to the server only; the app never sees or stores it.
    /// </summary>
    [RelayCommand]
    private async Task FixPermissionAsync()
    {
        if (SelectedTarget is not { } target) return;
        var title = "SSH kullanıcısı docker grubuna eklensin mi?";
        if (!await _host.PromptAsync(new CriticalConfirmViewModel(target.Server.Name, target.IsProduction ? "Production’da " + title : title,
                "sudo usermod -aG docker \"$USER\"\n\nTerminal açılır; sudo parolanızı orada bir kez girersiniz (uygulama görmez, saklamaz). " +
                "docker grubundaki kullanıcı fiilen root yetkisine sahiptir.",
                "Terminalde çalıştır", requireTyping: target.IsProduction,
                lead: $"Sunucu: {target.Server.Name}. Bu bir yetki değişikliğidir.")))
            return;
        StatusText = "Terminalde komut tamamlanınca “Yeniden bağlan”a basın.";
        await _host.OpenTerminalAsync(target.Server, target.Endpoint, DockerHost.GrantAccessCommand, $"docker izni · {target.Server.Name}");
    }

    /// <summary>Closes the connection (vault locked, server removed).</summary>
    /// <summary>Opens the tab on the server (its detail page or menu) and connects.</summary>
    public void Select(Guid serverId)
    {
        if (Targets.FirstOrDefault(t => t.Server.Id == serverId) is { } target && target != SelectedTarget)
            SelectedTarget = target;
        else if (!IsConnected && SelectedTarget is not null)
            _ = ConnectAsync();
    }

    public void Disconnect() => Disconnect(keepTarget: false);

    private void Disconnect(bool keepTarget)
    {
        StopFollowing();
        _docker?.Dispose();
        _docker = null;
        IsConnected = false;
        Containers.Clear();
        OnPropertyChanged(nameof(CountText));
        SelectedContainer = null;
        StatusText = "Bağlı değil";
        if (!keepTarget)
        {
            _quietSelection = true;
            SelectedTarget = null;
            _quietSelection = false;
        }
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (_docker is not { } docker) return;
        try
        {
            var selected = SelectedContainer?.Container.Id;
            var containers = await Task.Run(() => docker.ListAsync(CancellationToken.None));
            if (_docker != docker) return;
            Containers.Clear();
            foreach (var c in containers) Containers.Add(new DockerRow(c, c.State switch
            {
                "running" => Green,
                "restarting" or "paused" => Orange,
                "dead" => Red,
                _ => c.Status.Contains("Exited (0)", StringComparison.Ordinal) ? Gray : c.State == "exited" ? Red : Gray,
            }));
            OnPropertyChanged(nameof(CountText));
            SelectedContainer = Containers.FirstOrDefault(c => c.Container.Id == selected);
        }
        catch (DockerException ex)
        {
            StatusText = ex.Message;
        }
    }

    private async Task LoadSelectionAsync()
    {
        Details.Clear();
        if (_docker is not { } docker || SelectedContainer is not { } row) return;
        try
        {
            if (IsLogs)
            {
                var text = await Task.Run(() => docker.LogsAsync(row.Container.Id, 500, CancellationToken.None));
                if (SelectedContainer != row) return;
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
                var details = await Task.Run(() => docker.InspectAsync(row.Container.Id, CancellationToken.None));
                if (SelectedContainer != row) return;
                foreach (var (key, value) in details) Details.Add(new InfoPair(key, value));
            }
        }
        catch (DockerException ex)
        {
            Logs = ex.Message;
        }
    }

    private async Task StartFollowingAsync()
    {
        StopFollowing();
        if (_docker is not { } docker || SelectedContainer is not { } row || !IsLogs) return;
        var cancel = new CancellationTokenSource();
        _follow = cancel;
        _logFlush.Start();
        try
        {
            await Task.Run(() => docker.FollowLogsAsync(row.Container.Id, AppendLog, cancel.Token), CancellationToken.None);
        }
        catch (DockerException ex)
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

    [RelayCommand]
    private Task StartAsync() => ActAsync(DockerAction.Start);

    [RelayCommand]
    private Task StopAsync() => ActAsync(DockerAction.Stop);

    [RelayCommand]
    private Task RestartAsync() => ActAsync(DockerAction.Restart);

    [RelayCommand]
    private Task RemoveAsync() => ActAsync(DockerAction.Remove);

    /// <summary>Stopping, restarting and removing ask first (server name on Production); starting does not.</summary>
    internal async Task ActAsync(DockerAction action)
    {
        if (_docker is not { } docker || SelectedContainer is not { } row || SelectedTarget is not { } target) return;
        var name = row.Container.Name;
        var confirmed = false;
        if (action != DockerAction.Start)
        {
            var (title, cta) = action switch
            {
                DockerAction.Stop => ($"“{name}” durdurulsun mu?", "Durdur"),
                DockerAction.Restart => ($"“{name}” yeniden başlatılsın mı?", "Yeniden başlat"),
                _ => ($"“{name}” silinsin mi?", "Sil"),
            };
            var detail = docker.Describe(action, name) + (action == DockerAction.Remove ? "\n\nContainer’ın yazılabilir katmanı da silinir; volume’ler kalır." : "");
            if (!await _host.PromptAsync(new CriticalConfirmViewModel(target.Server.Name, target.IsProduction ? "Production’da " + title : title,
                    detail, cta, requireTyping: target.IsProduction,
                    lead: target.IsProduction ? null : $"Sunucu: {target.Server.Name}. Hizmet kısa süre kesintiye uğrayabilir.")))
                return;
            confirmed = target.IsProduction;
        }

        IsBusy = true;
        int? exit = 0;
        try
        {
            await Task.Run(() => docker.ActAsync(row.Container.Id, action, CancellationToken.None));
            _host.ShowToast(action switch
            {
                DockerAction.Start => $"{name} başlatıldı",
                DockerAction.Stop => $"{name} durduruldu",
                DockerAction.Restart => $"{name} yeniden başlatıldı",
                _ => $"{name} silindi",
            });
        }
        catch (DockerException ex)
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
            await _commands.AddHistoryAsync(new CommandHistoryEntry(0, target.Server.Id, target.Server.Name, docker.Describe(action, name),
                CommandSource.CommandCenter, exit, confirmed, DateTimeOffset.Now));
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            // History is a convenience.
        }
        await RefreshAsync();
    }

    [RelayCommand]
    private async Task OpenTerminalAsync()
    {
        if (_docker is not { } docker || SelectedContainer is not { } row || SelectedTarget is not { } target) return;
        await _host.OpenTerminalAsync(target.Server, target.Endpoint, docker.ExecCommand(row.Container.Name), $"{row.Container.Name} · {target.Server.Name}");
    }
}
