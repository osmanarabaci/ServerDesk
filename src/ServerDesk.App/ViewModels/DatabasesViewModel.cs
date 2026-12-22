using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerDesk.App.Presentation;
using ServerDesk.App.Services;
using ServerDesk.Core.Commands;
using ServerDesk.Core.Databases;
using ServerDesk.Core.Inventory;
using ServerDesk.Infrastructure.Databases;
using ServerDesk.Infrastructure.Ssh;

namespace ServerDesk.App.ViewModels;

/// <summary>A database endpoint from the inventory (design: dbConns).</summary>
public sealed record DbConnectionItem(Server Server, ServerEndpoint Endpoint, DbEngine Engine, EnvironmentStyle Environment)
{
    public string Name => Server.Name;

    public string? Database => DbSql.DatabaseName(Endpoint);

    public string Detail => $"{DbSql.EngineName(Engine)} · {Server.Host}:{Endpoint.Port}" + (Database is { } db ? $" · {db}" : "");

    public bool IsProduction => Server.Environment == ServerEnvironment.Production;

    public ServerEndpoint? Ssh => Server.Endpoints.FirstOrDefault(e => e.Protocol == EndpointProtocol.Ssh);
}

public sealed record DbObjectRow(DbObject Item)
{
    public string Name => Item.DisplayName;

    public string Icon => Item.IsView ? "visibility" : "table";
}

/// <summary>
/// Databases page (design: db): connections from the inventory, tables, a query editor and the
/// result grid. Read-only by default; turning it off on Production asks for the server name on
/// every run. Queries (text and success only, never data) go to the Command Center history.
/// </summary>
public sealed partial class DatabasesViewModel : ObservableObject
{
    /// <summary>A connection was established: server and endpoint ids (recent connections).</summary>
    public event Action<Guid, Guid>? Opened;

    private static readonly IBrush Green = new SolidColorBrush(Color.Parse("#34C759"));
    private static readonly IBrush Orange = new SolidColorBrush(Color.Parse("#FF9F0A"));
    private static readonly IBrush Red = new SolidColorBrush(Color.Parse("#FF3B30"));
    private static readonly IBrush Gray = new SolidColorBrush(Color.Parse("#8E8E93"));

    private readonly InventoryStore _store;
    private readonly ISshHost _host;
    private readonly CommandStore _commands;
    private DbSession? _session;
    private CancellationTokenSource? _running;
    private bool _quietSelection;

    public DatabasesViewModel(InventoryStore store, ISshHost host, CommandStore commands)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(commands);
        _store = store;
        _host = host;
        _commands = commands;
        _store.Changed += (_, _) => Reload();
        Reload();
    }

    public ObservableCollection<DbConnectionItem> Connections { get; } = [];

    public bool HasConnections => Connections.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanTunnel), nameof(IsProduction), nameof(CanReconnect))]
    public partial DbConnectionItem? SelectedConnection { get; set; }

    public bool IsProduction => SelectedConnection?.IsProduction == true;

    /// <summary>The server also has SSH, so the database can be reached through it.</summary>
    public bool CanTunnel => SelectedConnection?.Ssh is not null;

    [ObservableProperty]
    public partial bool UseTunnel { get; set; }

    public ObservableCollection<DbObjectRow> Objects { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConnected), nameof(CanRun), nameof(CanReconnect))]
    public partial bool Connected { get; private set; }

    public bool IsConnected => Connected;

    public bool CanReconnect => SelectedConnection is not null && !Connected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRun))]
    public partial bool IsRunning { get; private set; }

    public bool CanRun => Connected && !IsRunning;

    [ObservableProperty]
    public partial string ConnectionText { get; private set; } = "Bir bağlantı seçin";

    [ObservableProperty]
    public partial string Query { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReadOnlyText))]
    public partial bool IsReadOnly { get; set; } = true;

    public string ReadOnlyText => IsReadOnly ? "Salt-okunur" : "Yazma açık";

    [ObservableProperty]
    public partial IReadOnlyList<string> Columns { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<string[]> Rows { get; private set; } = [];

    [ObservableProperty]
    public partial string StatusText { get; private set; } = Views.KeyHint.Localize("Hazır · ⌘↵ ile çalıştırın");

    [ObservableProperty]
    public partial IBrush StatusColor { get; private set; } = Gray;

    public bool HasResult => Columns.Count > 0;

    private void Reload()
    {
        var selected = (SelectedConnection?.Server.Id, SelectedConnection?.Endpoint.Id);
        Connections.Clear();
        foreach (var server in _store.Snapshot.Servers.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase))
        foreach (var endpoint in server.Endpoints)
            if (DbSql.EngineOf(endpoint.Protocol) is { } engine)
                Connections.Add(new DbConnectionItem(server, endpoint, engine, EnvironmentStyle.For(server.Environment)));
        OnPropertyChanged(nameof(HasConnections));

        var match = Connections.FirstOrDefault(c => (c.Server.Id, c.Endpoint.Id) == selected);
        if (match is null && selected.Item1 is not null) _ = DisconnectAsync();
        _quietSelection = true;
        SelectedConnection = match;
        _quietSelection = false;
    }

    partial void OnSelectedConnectionChanged(DbConnectionItem? value)
    {
        if (_quietSelection) return;
        UseTunnel = false;
        _ = ConnectAsync();
    }

    partial void OnUseTunnelChanged(bool value)
    {
        if (!_quietSelection && SelectedConnection is not null) _ = ConnectAsync();
    }

    /// <summary>Opens the page on an endpoint (server detail "Aç").</summary>
    public void Select(Guid serverId, Guid endpointId)
    {
        if (Connections.FirstOrDefault(c => c.Server.Id == serverId && c.Endpoint.Id == endpointId) is { } item && item != SelectedConnection)
            SelectedConnection = item;
        else if (!Connected && SelectedConnection is not null)
            _ = ConnectAsync();
    }

    [RelayCommand]
    private Task ReconnectAsync() => ConnectAsync();

    private async Task ConnectAsync()
    {
        await DisconnectAsync(keepSelection: true);
        if (SelectedConnection is not { } item) return;

        ConnectionText = $"{item.Name} bağlanıyor…";
        if (await _host.ResolvePasswordLoginAsync(item.Server, item.Endpoint) is not { } login)
        {
            if (SelectedConnection == item) ConnectionText = "Bağlantı iptal edildi";
            return;
        }

        DbTunnel? tunnel = null;
        if (UseTunnel && item.Ssh is { } ssh)
        {
            if (await _host.ResolveSshLoginAsync(item.Server, ssh) is not { } sshLogin)
            {
                if (SelectedConnection == item) ConnectionText = "Bağlantı iptal edildi";
                return;
            }
            tunnel = new DbTunnel(sshLogin.Target, sshLogin.Auth, _host.VerifyHostKeyAsync);
        }

        var target = new DbTarget(item.Engine, item.Server.Host, item.Endpoint.Port, login.User, login.Password, item.Database);
        Task<bool> Verify(DbCertificate c) => _host.VerifyCertificateAsync(c.Host, c.Port, c.Fingerprint, c.Subject);
        try
        {
            DbSession session;
            try
            {
                session = await Task.Run(() => DbSession.OpenAsync(target, tunnel, Verify, trustSqlServerCertificate: false, CancellationToken.None));
            }
            catch (DbCertificateUntrustedException ex)
            {
                // SQL Server only: the driver cannot pin a certificate, so the choice is explicit, per connection.
                var proceed = await _host.PromptAsync(new CriticalConfirmViewModel(item.Server.Name, "SQL Server sertifikası doğrulanamadı",
                    $"{ex.Message}\n\nDoğrulamadan bağlanırsanız bağlantı şifreli olur ama karşıdaki sunucunun gerçekten {item.Server.Host} olduğu " +
                    "kanıtlanmaz. Güvenli seçenek: SSH tüneli ya da sunucuya güvenilen bir sertifika kurmak.",
                    "Doğrulamadan bağlan", requireTyping: item.IsProduction,
                    lead: $"Sunucu: {item.Server.Name}. Onay yalnızca bu bağlantı için geçerli."));
                if (!proceed)
                {
                    if (SelectedConnection == item) ConnectionText = "Sertifika doğrulanamadı; bağlanılmadı";
                    return;
                }
                session = await Task.Run(() => DbSession.OpenAsync(target, tunnel, Verify, trustSqlServerCertificate: true, CancellationToken.None));
            }
            if (SelectedConnection != item)
            {
                await session.DisposeAsync();
                return;
            }
            _session = session;
            Connected = true;
            Opened?.Invoke(item.Server.Id, item.Endpoint.Id);
            ConnectionText = $"{DbSql.EngineName(session.Engine)} {Short(session.ServerVersion)} · {login.User}@{item.Server.Host}" +
                             (session.Database is { } db ? $"/{db}" : "") + " · " + session.Security;
            if (Query.Length == 0) Query = "SELECT 1;";
            await LoadObjectsAsync();
        }
        catch (Exception ex) when (ex is DbSessionException or SshSessionException)
        {
            if (SelectedConnection == item) ConnectionText = ex.Message;
        }
    }

    private static string Short(string version) => version.Split(' ', 2)[0];

    private async Task LoadObjectsAsync()
    {
        if (_session is not { } session) return;
        try
        {
            var objects = await session.ListObjectsAsync(CancellationToken.None);
            if (_session != session) return; // another connection was picked meanwhile
            Objects.Clear();
            foreach (var o in objects) Objects.Add(new DbObjectRow(o));
        }
        catch (DbSessionException ex)
        {
            if (_session == session) _host.ShowToast(ex.Message);
        }
    }

    /// <summary>Closes the connection (vault locked, connection removed, another one picked).</summary>
    public Task DisconnectAsync() => DisconnectAsync(keepSelection: false);

    private async Task DisconnectAsync(bool keepSelection)
    {
        _running?.Cancel();
        if (_session is { } session)
        {
            _session = null;
            await session.DisposeAsync();
        }
        Connected = false;
        Objects.Clear();
        ConnectionText = SelectedConnection is null ? "Bir bağlantı seçin" : "Bağlı değil";
        if (!keepSelection)
        {
            _quietSelection = true;
            SelectedConnection = null;
            _quietSelection = false;
        }
    }

    [RelayCommand]
    private void OpenObject(DbObjectRow? row)
    {
        if (row is not null && _session is { } session) Query = DbSql.SelectTop(session.Engine, row.Item);
    }

    [RelayCommand]
    private void ToggleReadOnly() => IsReadOnly = !IsReadOnly;

    [RelayCommand]
    private async Task RunAsync()
    {
        if (_session is not { } session || SelectedConnection is not { } item || IsRunning || Query.Trim().Length == 0) return;
        var sql = Query.Trim();
        var readOnly = IsReadOnly;

        var confirmed = false;
        if (!readOnly && item.IsProduction)
        {
            if (!await _host.PromptAsync(new CriticalConfirmViewModel(item.Server.Name, "Production’da salt-okunur kapalı sorgu", sql, "Çalıştır", requireTyping: true)))
                return;
            confirmed = true;
        }

        using var cancel = new CancellationTokenSource();
        _running = cancel;
        IsRunning = true;
        StatusText = "Sorgu çalışıyor…";
        StatusColor = Orange;
        int? exit = 0;
        try
        {
            var result = await Task.Run(() => session.ExecuteAsync(sql, readOnly, DbSql.RowLimit, cancel.Token), CancellationToken.None);
            Columns = result.Columns;
            Rows = result.Rows.Select(r => r.Select(c => c ?? "NULL").ToArray()).ToList();
            OnPropertyChanged(nameof(HasResult));
            StatusText = Describe(result, confirmed);
            StatusColor = Green;
        }
        catch (OperationCanceledException)
        {
            StatusText = "Sorgu iptal edildi";
            StatusColor = Gray;
            exit = null;
        }
        catch (DbSessionException ex)
        {
            StatusText = ex.Message;
            StatusColor = Red;
            exit = 1;
        }
        finally
        {
            _running = null;
            IsRunning = false;
        }

        try
        {
            await _commands.AddHistoryAsync(new CommandHistoryEntry(0, item.Server.Id, item.Server.Name, sql, CommandSource.Database, exit, confirmed, DateTimeOffset.Now));
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            // History is a convenience.
        }
    }

    private static string Describe(QueryResult result, bool confirmed)
    {
        var parts = new List<string>();
        if (result.Columns.Count > 0) parts.Add(result.Truncated ? $"İlk {result.Rows.Count} satır (daha fazlası var)" : $"{result.Rows.Count} satır");
        else if (result.RecordsAffected >= 0) parts.Add($"{result.RecordsAffected} satır etkilendi");
        else parts.Add("Tamamlandı");
        parts.Add($"{result.Elapsed.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture)} ms");
        if (result.RolledBack) parts.Add("salt-okunur oturum, değişiklikler geri alındı");
        if (confirmed) parts.Add("Production onayı kayıtlı");
        return string.Join(" · ", parts);
    }

    [RelayCommand]
    private void Cancel() => _running?.Cancel();
}
