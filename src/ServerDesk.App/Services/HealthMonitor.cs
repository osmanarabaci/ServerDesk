using Avalonia.Threading;
using ServerDesk.Core.Health;
using ServerDesk.Core.Inventory;
using ServerDesk.Core.Vault;
using ServerDesk.Infrastructure.Health;
using ServerDesk.Infrastructure.Ssh;

namespace ServerDesk.App.Services;

/// <summary>
/// Background health checks (design: "Son tarama … · 16 eşzamanlı kontrol"). While the vault is
/// unlocked every server is checked every five minutes, at most 16 at a time, off the UI thread.
/// Checks never ask anything: SSH is used only with a vault profile and an already trusted host
/// key; otherwise only the port is checked and the reason is noted. Samples are kept 24 hours.
/// </summary>
public sealed class HealthMonitor : IDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    public const int Parallelism = 16;
    private static readonly TimeSpan PortTimeout = TimeSpan.FromSeconds(3);

    private readonly IHealthRepository _repository;
    private readonly InventoryStore _store;
    private readonly VaultService _vault;
    private readonly DispatcherTimer _timer = new() { Interval = Interval };
    private readonly Dictionary<Guid, List<HealthSample>> _history = [];
    private readonly HashSet<Guid> _checking = [];
    private CancellationTokenSource? _scan;

    public HealthMonitor(IHealthRepository repository, InventoryStore store, VaultService vault)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(vault);
        _repository = repository;
        _store = store;
        _vault = vault;
        _timer.Tick += async (_, _) => await ScanAllAsync();
    }

    /// <summary>Off in UI tests, which must not reach out to sample hosts.</summary>
    public bool AutoScan { get; set; } = true;

    private TimeSpan? _scanInterval = Interval;

    /// <summary>Time between scheduled scans; null turns them off (Ayarlar › Sağlık taraması).</summary>
    public TimeSpan? ScanInterval
    {
        get => _scanInterval;
        set
        {
            _scanInterval = value;
            if (value is not { } interval)
            {
                _timer.Stop();
                return;
            }
            _timer.Interval = interval;
            if (AutoScan && _vault.IsUnlocked && !_timer.IsEnabled) _timer.Start();
        }
    }

    public bool IsScanning => _scan is not null;

    public DateTimeOffset? LastScanAt { get; private set; }

    /// <summary>Raised on the UI thread when a scan starts or ends and after a single check.</summary>
    public event EventHandler? Changed;

    public HealthSample? Latest(Guid serverId) =>
        _history.TryGetValue(serverId, out var samples) && samples.Count > 0 ? samples[^1] : null;

    /// <summary>The last 24 hours for the server, oldest first.</summary>
    public IReadOnlyList<HealthSample> History(Guid serverId) =>
        _history.TryGetValue(serverId, out var samples) ? samples : [];

    public bool IsChecking(Guid serverId) => _checking.Contains(serverId);

    /// <summary>Loads the stored last 24 hours (call once at start-up).</summary>
    public async Task LoadAsync()
    {
        var since = DateTimeOffset.UtcNow - HealthRules.Retention;
        foreach (var sample in await _repository.LoadSinceAsync(since)) Remember(sample);
        var times = _history.Values.SelectMany(h => h).Select(s => s.At).ToList();
        LastScanAt = times.Count > 0 ? times.Max() : null;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Starts the timer and scans right away (vault unlocked).</summary>
    public void Start()
    {
        if (!AutoScan || _scanInterval is null || _timer.IsEnabled) return;
        _timer.Start();
        _ = ScanAllAsync();
    }

    /// <summary>Stops the timer and any running scan (vault locked).</summary>
    public void Stop()
    {
        _timer.Stop();
        _scan?.Cancel();
    }

    /// <summary>Checks every server; does nothing when a scan is already running.</summary>
    public async Task ScanAllAsync()
    {
        if (_scan is not null || !_vault.IsUnlocked) return;
        var cancel = new CancellationTokenSource();
        _scan = cancel;
        Changed?.Invoke(this, EventArgs.Empty);
        try
        {
            using var gate = new SemaphoreSlim(Parallelism);
            var tasks = _store.Snapshot.Servers.Select(async server =>
            {
                await gate.WaitAsync(cancel.Token);
                try
                {
                    return await MeasureSafelyAsync(server, cancel.Token);
                }
                finally
                {
                    gate.Release();
                }
            }).ToList();
            var samples = await Task.WhenAll(tasks);
            foreach (var sample in samples) Remember(sample);
            LastScanAt = DateTimeOffset.Now;
            await SaveAsync(samples);
        }
        catch (OperationCanceledException)
        {
            // Locked mid-scan: keep what was stored before.
        }
        finally
        {
            _scan = null;
            cancel.Dispose();
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>"Şimdi kontrol et" for one server; follows the same no-prompt rules.</summary>
    public async Task<HealthSample?> CheckAsync(Server server)
    {
        ArgumentNullException.ThrowIfNull(server);
        if (!_vault.IsUnlocked || !_checking.Add(server.Id)) return null;
        Changed?.Invoke(this, EventArgs.Empty);
        try
        {
            var sample = await MeasureSafelyAsync(server, CancellationToken.None);
            Remember(sample);
            await SaveAsync([sample]);
            return sample;
        }
        finally
        {
            _checking.Remove(server.Id);
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>One server with an odd address or reply must not end the scan of all the others.</summary>
    private async Task<HealthSample> MeasureSafelyAsync(Server server, CancellationToken cancellationToken)
    {
        try
        {
            return await MeasureAsync(server, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new HealthSample(server.Id, DateTimeOffset.Now, HealthStatus.Unknown, null, null, null, null, null, null,
                $"Kontrol edilemedi: {ex.Message}");
        }
    }

    /// <summary>Runs on the UI thread except for the network work, which goes to the thread pool.</summary>
    internal async Task<HealthSample> MeasureAsync(Server server, CancellationToken cancellationToken)
    {
        var ssh = server.Endpoints.FirstOrDefault(e => e.Protocol == EndpointProtocol.Ssh);
        var rdp = server.Endpoints.FirstOrDefault(e => e.Protocol == EndpointProtocol.Rdp);
        string? note = null;
        if (ssh is null && server.Os == ServerOs.Windows && rdp is not null && PasswordLogin(rdp) is { } windows)
        {
            // Windows without SSH: WinRM with the RDP profile, only when 5985 answers.
            if (await Task.Run(() => HealthProbe.PortOpenAsync(server.Host, HealthProbe.WinRmPort, PortTimeout, cancellationToken), cancellationToken))
            {
                try
                {
                    var reading = await Task.Run(() => HealthProbe.MeasureWinRmAsync(server.Host, windows.User, windows.Password, cancellationToken),
                        cancellationToken);
                    return HealthSample.From(server.Id, DateTimeOffset.Now, reading);
                }
                catch (Exception ex) when (ex is WinRmException or HealthProbeException or TimeoutException)
                {
                    note = $"Port açık. {ex.Message}";
                }
            }
            else
            {
                note = "Port açık. CPU/RAM/disk için WinRM (5985) ya da OpenSSH gerekli; 5985 yanıt vermiyor";
            }
        }
        else if (ssh is null)
        {
            note = server.Os == ServerOs.Windows
                ? "Port açık. CPU/RAM/disk için RDP bağlantısına parolalı bir kasa profili atayın (WinRM) ya da OpenSSH ekleyin"
                : "Port açık. CPU/RAM/disk için sunucuya bir SSH bağlantısı ekleyin";
        }
        else if (Login(ssh) is not { } login)
        {
            note = "Port açık. CPU/RAM/disk için SSH bağlantısına bir kasa profili atayın";
        }
        else
        {
            var untrusted = false;
            Task<bool> KnownKeysOnly(SshHostKey key) => Dispatcher.UIThread.InvokeAsync(() =>
            {
                var trusted = _vault.IsUnlocked && _vault.VerifyHostKey(key.Host, key.Port, key.Algorithm, key.Fingerprint).Status == HostKeyStatus.Trusted;
                untrusted |= !trusted;
                return trusted;
            }).GetTask();
            try
            {
                var target = new SshTarget(server.Host, ssh.Port, login.User);
                var reading = await Task.Run(() => HealthProbe.MeasureAsync(target, login.Auth, KnownKeysOnly, server.Os == ServerOs.Windows, cancellationToken),
                    cancellationToken);
                return HealthSample.From(server.Id, DateTimeOffset.Now, reading);
            }
            catch (SshSessionException ex)
            {
                note = untrusted ? "Port açık. Host key henüz güvenilmedi; bir kez terminalden bağlanın" : $"Port açık. {ex.Message}";
            }
            catch (Exception ex) when (ex is HealthProbeException or TimeoutException)
            {
                note = $"Port açık. {ex.Message}";
            }
        }

        var port = ssh?.Port ?? rdp?.Port ?? (server.Endpoints.Count > 0 ? server.Endpoints[0].Port : null);
        if (port is not { } open)
            return new HealthSample(server.Id, DateTimeOffset.Now, HealthStatus.Unknown, null, null, null, null, null, null, "Bağlantı tanımlı değil");
        var reachable = await Task.Run(() => HealthProbe.PortOpenAsync(server.Host, open, PortTimeout, cancellationToken), cancellationToken);
        return HealthSample.Reachability(server.Id, DateTimeOffset.Now, reachable, reachable ? note! : $"{server.Host}:{open} yanıt vermiyor");
    }

    private sealed record LoginInfo(string User, SshAuth Auth);

    private sealed record PasswordInfo(string User, string Password);

    /// <summary>A vault profile with user name and password (WinRM signs in with a password).</summary>
    private PasswordInfo? PasswordLogin(ServerEndpoint endpoint) =>
        _vault.IsUnlocked && endpoint.CredentialId is { } id && _vault.Find(id) is { Username: { Length: > 0 } user, Password: { Length: > 0 } password }
            ? new PasswordInfo(user, password)
            : null;

    /// <summary>A complete vault profile for the endpoint, or null (background checks never ask).</summary>
    private LoginInfo? Login(ServerEndpoint endpoint)
    {
        if (!_vault.IsUnlocked || endpoint.CredentialId is not { } id || _vault.Find(id) is not { } credential) return null;
        if (string.IsNullOrEmpty(credential.Username)) return null;
        if (credential.Kind == CredentialKind.SshKey && credential.PrivateKey is { Length: > 0 } key)
            return new LoginInfo(credential.Username, new SshAuth(null, key, credential.Passphrase));
        return credential.Password is { Length: > 0 } password ? new LoginInfo(credential.Username, new SshAuth(password, null, null)) : null;
    }

    private void Remember(HealthSample sample)
    {
        if (!_history.TryGetValue(sample.ServerId, out var samples)) _history[sample.ServerId] = samples = [];
        samples.Add(sample);
        var cutoff = DateTimeOffset.UtcNow - HealthRules.Retention;
        samples.RemoveAll(s => s.At < cutoff);
    }

    private async Task SaveAsync(IReadOnlyList<HealthSample> samples)
    {
        try
        {
            await _repository.AddAsync(samples);
            await _repository.PruneAsync(DateTimeOffset.UtcNow - HealthRules.Retention);
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            // Samples stay in memory; history on disk is a convenience.
        }
    }

    public void Dispose()
    {
        _timer.Stop();
        _scan?.Cancel();
    }
}
