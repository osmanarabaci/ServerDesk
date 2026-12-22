using System.Collections;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerDesk.App.Presentation;
using ServerDesk.App.Services;
using ServerDesk.Core.Files;
using ServerDesk.Core.Inventory;
using ServerDesk.Infrastructure.Sftp;
using ServerDesk.Infrastructure.Ssh;

namespace ServerDesk.App.ViewModels;

/// <summary>A row in either file pane.</summary>
public sealed record FileRow(string Name, string FullPath, bool IsDirectory, bool IsSymlink, long Size, DateTimeOffset Modified)
{
    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");

    public string Icon => IsDirectory ? "folder" : "draft";

    public string SizeText => IsDirectory ? "—" : FileNames.FormatSize(Size);

    public string ModifiedText
    {
        get
        {
            var local = Modified.ToLocalTime();
            if (local.Date == DateTime.Today) return "Bugün " + local.ToString("HH:mm", Turkish);
            if (local.Date == DateTime.Today.AddDays(-1)) return "Dün";
            return local.ToString(local.Year == DateTime.Today.Year ? "d MMM" : "d MMM yyyy", Turkish);
        }
    }

    internal RemoteEntry ToRemote() => new(Name, FullPath, IsDirectory, IsSymlink, Size, Modified);

    internal static FileRow From(RemoteEntry e) => new(e.Name, e.FullPath, e.IsDirectory, e.IsSymlink, e.Size, e.Modified);
}

public enum TransferState
{
    Pending,
    Running,
    Verifying,
    Done,
    Failed,
    Cancelled,
}

/// <summary>One file in the transfer queue (design: Aktarımlar).</summary>
public sealed partial class TransferRowViewModel : ObservableObject, IDisposable
{
    private static readonly IBrush Green = new SolidColorBrush(Color.Parse("#34C759"));
    private static readonly IBrush Orange = new SolidColorBrush(Color.Parse("#FF9F0A"));
    private static readonly IBrush Red = new SolidColorBrush(Color.Parse("#FF3B30"));
    private static readonly IBrush Gray = new SolidColorBrush(Color.Parse("#8E8E93"));

    private readonly CancellationTokenSource _cancel = new();
    private readonly Stopwatch _clock = new();

    public TransferRowViewModel(SftpSession session, TransferDirection direction, string name, string localPath, string remotePath, long size)
    {
        Session = session;
        Direction = direction;
        Name = name;
        LocalPath = localPath;
        RemotePath = remotePath;
        Size = size;
        StatusText = "Sırada · " + FileNames.FormatSize(size);
    }

    internal SftpSession Session { get; }

    public TransferDirection Direction { get; }

    public string Name { get; }

    public string LocalPath { get; }

    public string RemotePath { get; }

    public long Size { get; }

    public string Icon => Direction == TransferDirection.Upload ? "arrow_upward" : "arrow_downward";

    public string Target => Direction == TransferDirection.Upload ? Core.Files.RemotePath.Parent(RemotePath) : Path.GetDirectoryName(LocalPath) ?? "";

    internal CancellationToken Token => _cancel.Token;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActive))]
    public partial TransferState State { get; private set; }

    public bool IsActive => State is TransferState.Pending or TransferState.Running or TransferState.Verifying;

    [ObservableProperty]
    public partial double Progress { get; private set; }

    [ObservableProperty]
    public partial string StatusText { get; private set; }

    [ObservableProperty]
    public partial IBrush StatusColor { get; private set; } = Gray;

    [ObservableProperty]
    public partial IBrush BarColor { get; private set; } = new SolidColorBrush(Color.Parse("#0A84FF"));

    internal void Start()
    {
        State = TransferState.Running;
        _clock.Start();
        Report(0);
    }

    internal void Report(long bytes)
    {
        if (State != TransferState.Running) return;
        Progress = Size == 0 ? 1 : Math.Clamp((double)bytes / Size, 0, 1);
        var seconds = _clock.Elapsed.TotalSeconds;
        var speed = seconds > 0.5 ? $" · {FileNames.FormatSize((long)(bytes / seconds))}/sn" : "";
        StatusText = $"{FileNames.FormatSize(bytes)} / {FileNames.FormatSize(Size)}{speed}";
    }

    internal void Verifying()
    {
        State = TransferState.Verifying;
        Progress = 1;
        StatusText = "Doğrulanıyor…";
    }

    internal void Finish(TransferVerification verification)
    {
        State = verification.Kind == VerificationKind.Mismatch ? TransferState.Failed : TransferState.Done;
        (StatusText, StatusColor, BarColor) = verification.Kind switch
        {
            VerificationKind.Sha256 => ("✓ " + verification.Detail, Green, Green),
            VerificationKind.SizeOnly => ("✓ " + verification.Detail, Orange, Orange),
            _ => ("✕ " + verification.Detail, Red, Red),
        };
    }

    internal void Fail(string message)
    {
        State = TransferState.Failed;
        StatusText = "✕ " + message;
        StatusColor = Red;
        BarColor = Red;
    }

    internal void MarkCancelled()
    {
        State = TransferState.Cancelled;
        StatusText = "İptal edildi";
        StatusColor = Gray;
        BarColor = Gray;
    }

    [RelayCommand]
    public void Cancel()
    {
        if (!IsActive) return;
        _cancel.Cancel();
        if (State == TransferState.Pending) MarkCancelled();
    }

    public void Dispose() => _cancel.Dispose();
}

public enum SftpState
{
    Disconnected,
    Connecting,
    Connected,
    Failed,
}

/// <summary>
/// SFTP page (design: sftp): this computer on the left, the server on the right, a transfer queue
/// below. Transfers run one at a time, write to partial files and are verified (SHA-256 where the
/// server can compute it). On Production, deleting and overwriting need the server name typed.
/// </summary>
public sealed partial class SftpViewModel : ObservableObject
{
    /// <summary>A connection was established: server and endpoint ids (recent connections).</summary>
    public event Action<Guid, Guid>? Opened;

    private readonly InventoryStore _store;
    private readonly ISshHost _host;
    private SftpSession? _session;
    private bool _processing;
    private bool _quietSelection;

    public SftpViewModel(InventoryStore store, ISshHost host)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(host);
        _store = store;
        _host = host;
        _store.Changed += (_, _) => ReloadTargets();
        ReloadTargets();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var downloads = Path.Combine(home, "Downloads");
        NavigateLocal(Directory.Exists(downloads) ? downloads : home);
    }

    public ObservableCollection<CommandTarget> Targets { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProduction), nameof(HasTarget))]
    public partial CommandTarget? SelectedTarget { get; set; }

    public bool HasTarget => SelectedTarget is not null;

    public bool IsProduction => SelectedTarget?.IsProduction == true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConnected), nameof(IsConnecting), nameof(CanReconnect))]
    public partial SftpState State { get; private set; }

    public bool IsConnected => State == SftpState.Connected;

    public bool IsConnecting => State == SftpState.Connecting;

    public bool CanReconnect => State is SftpState.Failed or SftpState.Disconnected && SelectedTarget is not null;

    [ObservableProperty]
    public partial string StatusText { get; private set; } = "Bir sunucu seçin";

    public ObservableCollection<FileRow> LocalEntries { get; } = [];

    public ObservableCollection<FileRow> RemoteEntries { get; } = [];

    [ObservableProperty]
    public partial string LocalPath { get; private set; } = "";

    [ObservableProperty]
    public partial string RemotePath { get; private set; } = "";

    [ObservableProperty]
    public partial IReadOnlyList<PathCrumb> LocalCrumbs { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<PathCrumb> RemoteCrumbs { get; private set; } = [];

    public ObservableCollection<TransferRowViewModel> Transfers { get; } = [];

    public bool HasTransfers => Transfers.Count > 0;

    public bool RemoteIsEmpty => IsConnected && RemoteEntries.Count == 0;

    private void ReloadTargets()
    {
        var selected = SelectedTarget?.Server.Id;
        Targets.Clear();
        foreach (var server in _store.Snapshot.Servers.Where(s => s.Endpoints.Any(e => e.Protocol == EndpointProtocol.Ssh))
                     .OrderByDescending(s => s.IsFavorite).ThenBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase))
            Targets.Add(new CommandTarget(server, server.Endpoints.First(e => e.Protocol == EndpointProtocol.Ssh), EnvironmentStyle.For(server.Environment)));
        var match = Targets.FirstOrDefault(t => t.Server.Id == selected);
        if (match is null && selected is not null) Disconnect();
        // Same server with new details: keep the connection, swap the item silently.
        if (match is not null) SetTargetQuietly(match);
    }

    /// <summary>Changes the selection without reconnecting (same server, refreshed details; or cleared).</summary>
    private void SetTargetQuietly(CommandTarget? target)
    {
        _quietSelection = true;
        SelectedTarget = target;
        _quietSelection = false;
    }

    partial void OnSelectedTargetChanged(CommandTarget? value)
    {
        if (!_quietSelection) _ = ConnectAsync(value);
    }

    /// <summary>Opens the page on a server (server detail "SFTP").</summary>
    public void Select(Guid serverId)
    {
        if (Targets.FirstOrDefault(t => t.Server.Id == serverId) is { } target && target != SelectedTarget) SelectedTarget = target;
        else if (State != SftpState.Connected && SelectedTarget is not null) _ = ConnectAsync(SelectedTarget);
    }

    [RelayCommand]
    private Task ReconnectAsync() => ConnectAsync(SelectedTarget);

    private async Task ConnectAsync(CommandTarget? target)
    {
        Disconnect(keepTarget: true);
        if (target is null) return;

        State = SftpState.Connecting;
        StatusText = $"{target.Server.Name} sunucusuna bağlanılıyor…";
        if (await _host.ResolveSshLoginAsync(target.Server, target.Endpoint) is not { } login)
        {
            if (SelectedTarget == target) (State, StatusText) = (SftpState.Disconnected, "Bağlantı iptal edildi");
            return;
        }

        SftpSession? created = null;
        try
        {
            var opening = created = new SftpSession(login.Target, login.Auth, _host.VerifyHostKeyAsync);
            await Task.Run(() => opening.ConnectAsync(CancellationToken.None));
        }
        catch (SshSessionException ex)
        {
            created?.Dispose();
            if (SelectedTarget == target) (State, StatusText) = (SftpState.Failed, ex.Message);
            return;
        }
        var session = created;
        if (SelectedTarget != target)
        {
            session.Dispose(); // the user picked another server meanwhile
            return;
        }

        _session = session;
        State = SftpState.Connected;
        Opened?.Invoke(target.Server.Id, target.Endpoint.Id);
        StatusText = $"SFTP · {login.Target.Username}@{login.Target.Host}" + (login.Target.Port == 22 ? "" : $":{login.Target.Port}");
        await NavigateRemoteAsync(session.HomeDirectory);
    }

    /// <summary>Closes the connection and stops its transfers (vault locked, server removed).</summary>
    public void Disconnect() => Disconnect(keepTarget: false);

    private void Disconnect(bool keepTarget)
    {
        if (_session is { } session)
        {
            foreach (var row in Transfers.Where(t => t.Session == session && t.IsActive)) row.Cancel();
            _session = null;
            session.Dispose();
        }
        RemoteEntries.Clear();
        RemotePath = "";
        RemoteCrumbs = [];
        State = SftpState.Disconnected;
        StatusText = "Bağlı değil";
        if (!keepTarget) SetTargetQuietly(null);
        OnPropertyChanged(nameof(RemoteIsEmpty));
        OnPropertyChanged(nameof(CanReconnect));
    }

    // --- Navigation --------------------------------------------------------------------------

    public void NavigateLocal(string path)
    {
        try
        {
            var directory = new DirectoryInfo(path);
            var entries = directory.EnumerateFileSystemInfos()
                .Where(i => !i.Name.StartsWith('.') && !i.Attributes.HasFlag(FileAttributes.Hidden) && !i.Name.EndsWith(FileNames.PartialSuffix, StringComparison.Ordinal))
                .Select(i => new FileRow(i.Name, i.FullName, i is DirectoryInfo, i.LinkTarget is not null, i is FileInfo f ? f.Length : 0,
                    new DateTimeOffset(i.LastWriteTimeUtc, TimeSpan.Zero)))
                .OrderByDescending(r => r.IsDirectory).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            LocalEntries.Clear();
            foreach (var entry in entries) LocalEntries.Add(entry);
            LocalPath = directory.FullName;
            LocalCrumbs = Crumbs(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _host.ShowToast($"{Path.GetFileName(path)} açılamadı: {ex.Message}");
        }
    }

    private static List<PathCrumb> Crumbs(DirectoryInfo directory)
    {
        var crumbs = new List<PathCrumb>();
        for (var d = directory; d is not null; d = d.Parent) crumbs.Insert(0, new PathCrumb(d.Parent is null ? d.FullName : d.Name, d.FullName));
        return crumbs;
    }

    private int _remoteNavigation;

    public async Task NavigateRemoteAsync(string path)
    {
        if (_session is not { } session) return;
        var navigation = ++_remoteNavigation;
        try
        {
            var entries = await session.ListAsync(path, CancellationToken.None);
            if (_session != session || navigation != _remoteNavigation) return; // a slow folder must not replace the one opened after it
            RemoteEntries.Clear();
            foreach (var entry in entries.Where(e => !e.Name.EndsWith(FileNames.PartialSuffix, StringComparison.Ordinal))
                         .OrderByDescending(e => e.IsDirectory).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase))
                RemoteEntries.Add(FileRow.From(entry));
            RemotePath = path;
            RemoteCrumbs = Core.Files.RemotePath.Crumbs(path);
            OnPropertyChanged(nameof(RemoteIsEmpty));
        }
        catch (SftpOperationException ex)
        {
            _host.ShowToast(ex.Message);
        }
    }

    /// <summary>Double click: folders open, files do nothing.</summary>
    public async Task OpenAsync(FileRow row, bool remote)
    {
        if (!row.IsDirectory) return;
        if (remote) await NavigateRemoteAsync(row.FullPath);
        else NavigateLocal(row.FullPath);
    }

    [RelayCommand]
    private void GoLocal(PathCrumb? crumb)
    {
        if (crumb is not null) NavigateLocal(crumb.Path);
    }

    [RelayCommand]
    private async Task GoRemoteAsync(PathCrumb? crumb)
    {
        if (crumb is not null) await NavigateRemoteAsync(crumb.Path);
    }

    [RelayCommand]
    private void LocalUp()
    {
        if (Directory.GetParent(LocalPath) is { } parent) NavigateLocal(parent.FullName);
    }

    [RelayCommand]
    private async Task RemoteUpAsync()
    {
        if (RemotePath.Length > 0) await NavigateRemoteAsync(Core.Files.RemotePath.Parent(RemotePath));
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        NavigateLocal(LocalPath);
        if (RemotePath.Length > 0) await NavigateRemoteAsync(RemotePath);
    }

    // --- Transfers ---------------------------------------------------------------------------

    [RelayCommand]
    private Task UploadAsync(IList? selected) =>
        UploadPathsAsync((selected ?? Array.Empty<FileRow>()).OfType<FileRow>().Select(r => r.FullPath).ToList());

    [RelayCommand]
    private Task DownloadAsync(IList? selected) =>
        DownloadRowsAsync((selected ?? Array.Empty<FileRow>()).OfType<FileRow>().ToList());

    /// <summary>Uploads local files or folders into the open remote folder (also used for drops from Finder/Explorer).</summary>
    public async Task UploadPathsAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;
        if (_session is not { } session || SelectedTarget is not { } target)
        {
            _host.ShowToast("Önce bir sunucuya bağlanın.");
            return;
        }
        var destination = RemotePath;

        List<(string Local, string Remote, TransferEntry Entry)> items;
        try
        {
            items = await Task.Run(() => paths.SelectMany(path =>
            {
                var full = Path.GetFullPath(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                var parent = Path.GetDirectoryName(full)!;
                return LocalFiles.PlanUpload(full)
                    .Where(e => e.RelativePath.Split('/').All(FileNames.IsSafe))
                    .Select(e => (FileNames.LocalPathInside(parent, e.RelativePath), Core.Files.RemotePath.CombineRelative(destination, e.RelativePath), e));
            }).ToList());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _host.ShowToast($"Dosyalar okunamadı: {ex.Message}");
            return;
        }

        try
        {
            var conflicts = new List<(string Local, string Remote, TransferEntry Entry, RemoteEntry Existing)>();
            foreach (var item in items.Where(i => !i.Entry.IsDirectory))
                if (await session.StatAsync(item.Remote, CancellationToken.None) is { } existing)
                {
                    if (existing.IsDirectory)
                    {
                        _host.ShowToast($"{item.Entry.RelativePath}: sunucuda aynı adla bir klasör var; aktarım iptal edildi.");
                        return;
                    }
                    conflicts.Add((item.Local, item.Remote, item.Entry, existing));
                }

            var skip = await ResolveConflictsAsync(conflicts.Select(c => (c.Remote, Core.Files.RemotePath.Parent(c.Remote),
                Describe(c.Existing.Size, c.Existing.Modified), Describe(c.Entry.Size, LocalModified(c.Local)))).ToList());
            if (skip is null) return;
            var overwrite = conflicts.Where(c => !skip.Contains(c.Remote)).Select(c => c.Remote).ToList();
            if (overwrite.Count > 0 && target.IsProduction && !await ConfirmOnProductionAsync(target,
                    $"Production’da {overwrite.Count} dosyanın üzerine yazılacak", overwrite, "Üzerine yaz"))
                return;

            foreach (var item in items.Where(i => i.Entry.IsDirectory))
                await session.EnsureDirectoryAsync(item.Remote, CancellationToken.None);
            Enqueue(items.Where(i => !i.Entry.IsDirectory && !skip.Contains(i.Remote))
                .Select(i => new TransferRowViewModel(session, TransferDirection.Upload, i.Entry.RelativePath, i.Local, i.Remote, i.Entry.Size)));
            if (items.Any(i => i.Entry.IsDirectory)) await NavigateRemoteAsync(RemotePath);
        }
        catch (SftpOperationException ex)
        {
            _host.ShowToast(ex.Message);
        }
    }

    /// <summary>Downloads remote files or folders into the open local folder.</summary>
    public async Task DownloadRowsAsync(IReadOnlyList<FileRow> rows)
    {
        if (rows.Count == 0 || _session is not { } session) return;
        var destination = LocalPath;
        try
        {
            var items = new List<(string Local, string Remote, TransferEntry Entry)>();
            foreach (var row in rows)
            {
                var parent = Core.Files.RemotePath.Parent(row.FullPath);
                foreach (var entry in await session.PlanDownloadAsync(row.ToRemote(), CancellationToken.None))
                    items.Add((FileNames.LocalPathInside(destination, entry.RelativePath), Core.Files.RemotePath.CombineRelative(parent, entry.RelativePath), entry));
            }

            var conflicts = items.Where(i => !i.Entry.IsDirectory && (File.Exists(i.Local) || Directory.Exists(i.Local))).ToList();
            if (conflicts.FirstOrDefault(c => Directory.Exists(c.Local)) is { Local: not null } folder)
            {
                _host.ShowToast($"{folder.Entry.RelativePath}: bu bilgisayarda aynı adla bir klasör var; aktarım iptal edildi.");
                return;
            }
            var skip = await ResolveConflictsAsync(conflicts.Select(c => (c.Local, Path.GetDirectoryName(c.Local) ?? "",
                Describe(new FileInfo(c.Local).Length, LocalModified(c.Local)), Describe(c.Entry.Size, null))).ToList());
            if (skip is null) return;

            foreach (var item in items.Where(i => i.Entry.IsDirectory)) Directory.CreateDirectory(item.Local);
            Enqueue(items.Where(i => !i.Entry.IsDirectory && !skip.Contains(i.Local))
                .Select(i => new TransferRowViewModel(session, TransferDirection.Download, i.Entry.RelativePath, i.Local, i.Remote, i.Entry.Size)));
            if (items.Any(i => i.Entry.IsDirectory)) NavigateLocal(LocalPath);
        }
        catch (SftpOperationException ex)
        {
            _host.ShowToast(ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _host.ShowToast($"İndirme hazırlanamadı: {ex.Message}");
        }
    }

    private static string Describe(long size, DateTimeOffset? modified) =>
        FileNames.FormatSize(size) + (modified is { } m ? " · " + new FileRow("", "", false, false, 0, m).ModifiedText : "");

    private static DateTimeOffset LocalModified(string path) => new(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);

    /// <summary>Asks about each conflict (or applies "all"); returns the targets to skip, or null when cancelled.</summary>
    private async Task<HashSet<string>?> ResolveConflictsAsync(List<(string Target, string Where, string Existing, string Incoming)> conflicts)
    {
        var skip = new HashSet<string>(StringComparer.Ordinal);
        ConflictChoice? forAll = null;
        for (var i = 0; i < conflicts.Count; i++)
        {
            var (target, where, existing, incoming) = conflicts[i];
            var choice = forAll;
            if (choice is null)
            {
                var answer = await _host.PromptAsync(new ConflictPromptViewModel(Path.GetFileName(target.TrimEnd('/')), where, existing, incoming, conflicts.Count - i));
                if (answer is null) return null;
                choice = answer.Choice;
                if (answer.ApplyToAll) forAll = answer.Choice;
            }
            if (choice == ConflictChoice.Skip) skip.Add(target);
        }
        return skip;
    }

    private Task<bool> ConfirmOnProductionAsync(CommandTarget target, string title, IReadOnlyList<string> paths, string confirmText) =>
        _host.PromptAsync(new CriticalConfirmViewModel(target.Server.Name, title, ListText(paths), confirmText, requireTyping: true));

    private static string ListText(IReadOnlyList<string> paths) =>
        string.Join("\n", paths.Take(8)) + (paths.Count > 8 ? $"\n… ve {paths.Count - 8} öğe daha" : "");

    private void Enqueue(IEnumerable<TransferRowViewModel> rows)
    {
        foreach (var row in rows) Transfers.Add(row);
        OnPropertyChanged(nameof(HasTransfers));
        _ = ProcessQueueAsync();
    }

    private async Task ProcessQueueAsync()
    {
        if (_processing) return;
        _processing = true;
        try
        {
            while (Transfers.FirstOrDefault(t => t.State == TransferState.Pending) is { } row)
                await RunAsync(row);
        }
        finally
        {
            _processing = false;
        }
        await RefreshCommand.ExecuteAsync(null);
    }

    private static async Task RunAsync(TransferRowViewModel row)
    {
        row.Start();
        var progress = new Progress<long>(row.Report);
        try
        {
            if (row.Direction == TransferDirection.Upload)
                await row.Session.UploadAsync(row.LocalPath, row.RemotePath, progress, row.Token);
            else
                await row.Session.DownloadAsync(row.RemotePath, row.LocalPath, progress, row.Token);
            row.Verifying();
            row.Finish(await row.Session.VerifyAsync(row.LocalPath, row.RemotePath, row.Token));
        }
        catch (OperationCanceledException)
        {
            row.MarkCancelled();
        }
        catch (ObjectDisposedException)
        {
            row.Fail("Bağlantı kapandı");
        }
        catch (Exception ex) when (ex is SftpOperationException or SshSessionException or IOException or UnauthorizedAccessException)
        {
            row.Fail(ex.Message);
        }
    }

    [RelayCommand]
    private void ClearFinished()
    {
        foreach (var row in Transfers.Where(t => !t.IsActive).ToList())
        {
            Transfers.Remove(row);
            row.Dispose();
        }
        OnPropertyChanged(nameof(HasTransfers));
    }

    // --- Remote file operations --------------------------------------------------------------

    [RelayCommand]
    private async Task NewRemoteFolderAsync()
    {
        if (_session is not { } session) return;
        var name = await _host.PromptAsync(new NamePromptViewModel("Yeni klasör", "Oluştur", "", Taken));
        if (name is null) return;
        try
        {
            await session.CreateDirectoryAsync(Core.Files.RemotePath.Combine(RemotePath, name), CancellationToken.None);
            await NavigateRemoteAsync(RemotePath);
        }
        catch (SftpOperationException ex)
        {
            _host.ShowToast(ex.Message);
        }
    }

    [RelayCommand]
    private async Task RenameRemoteAsync(FileRow? row)
    {
        if (row is null || _session is not { } session) return;
        var name = await _host.PromptAsync(new NamePromptViewModel($"“{row.Name}” yeniden adlandır", "Kaydet", row.Name,
            n => n == row.Name ? "Farklı bir ad yazın." : Taken(n)));
        if (name is null) return;
        try
        {
            await session.RenameAsync(row.FullPath, Core.Files.RemotePath.Combine(Core.Files.RemotePath.Parent(row.FullPath), name), CancellationToken.None);
            await NavigateRemoteAsync(RemotePath);
        }
        catch (SftpOperationException ex)
        {
            _host.ShowToast(ex.Message);
        }
    }

    private string? Taken(string name) =>
        RemoteEntries.Any(e => string.Equals(e.Name, name, StringComparison.Ordinal)) ? "Bu adla bir öğe zaten var." : null;

    [RelayCommand]
    private async Task DeleteRemoteAsync(IList? selected)
    {
        var rows = (selected ?? Array.Empty<FileRow>()).OfType<FileRow>().ToList();
        if (rows.Count == 0 || _session is not { } session || SelectedTarget is not { } target) return;
        var names = rows.Select(r => r.IsDirectory ? r.FullPath + "/ (içeriğiyle)" : r.FullPath).ToList();
        var title = rows.Count == 1 ? $"“{rows[0].Name}” silinsin mi?" : $"{rows.Count} öğe silinsin mi?";
        var confirmed = target.IsProduction
            ? await ConfirmOnProductionAsync(target, "Production’da silme: " + title, names, "Sil")
            : await _host.PromptAsync(new CriticalConfirmViewModel(target.Server.Name, title, ListText(names), "Sil", requireTyping: false));
        if (!confirmed) return;
        try
        {
            foreach (var row in rows) await session.DeleteAsync(row.ToRemote(), CancellationToken.None);
            _host.ShowToast(rows.Count == 1 ? $"“{rows[0].Name}” silindi" : $"{rows.Count} öğe silindi");
        }
        catch (SftpOperationException ex)
        {
            _host.ShowToast(ex.Message);
        }
        await NavigateRemoteAsync(RemotePath);
    }
}
