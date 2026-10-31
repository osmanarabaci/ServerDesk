using ServerDesk.Core;
using ServerDesk.Core.Vault;
using ServerDesk.Infrastructure.Vault;

namespace ServerDesk.App.Services;

/// <summary>Owns the unlocked vault session. Locking disposes it, which zeroes the data key.</summary>
public sealed class VaultService : IDisposable
{
    private VaultSession? _session;

    public VaultService(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        Path = paths.DefaultVault;
    }

    public string Path { get; }

    public bool Exists => File.Exists(Path);

    public bool IsUnlocked => _session is not null;

    public int CredentialCount => Credentials.Count;

    /// <summary>Credentials of the unlocked vault; empty while locked.</summary>
    public IReadOnlyList<VaultCredential> Credentials => _session?.Contents.Credentials ?? [];

    /// <summary>Raised when the vault locks or unlocks.</summary>
    public event EventHandler? StateChanged;

    /// <summary>Raised after credentials are saved or deleted.</summary>
    public event EventHandler? CredentialsChanged;

    public VaultCredential? Find(Guid id) => Credentials.FirstOrDefault(c => c.Id == id);

    /// <summary>"prod-ops (ed25519)" / "prod-ad (parola)", as the design lists profiles.</summary>
    public string? DisplayName(Guid? id) => id is { } value && Find(value) is { } c ? DisplayName(c) : null;

    public string DisplayName(VaultCredential credential)
    {
        ArgumentNullException.ThrowIfNull(credential);
        return $"{credential.Label} ({KindText(credential)})";
    }

    /// <summary>"parola", or the key type ("ed25519"). Key parsing is cached per credential version.</summary>
    public string KindText(VaultCredential credential)
    {
        ArgumentNullException.ThrowIfNull(credential);
        if (credential.Kind == CredentialKind.Password) return "parola";
        if (_keyTypes.TryGetValue(credential, out var cached)) return cached;
        string name;
        try
        {
            name = SshKeyInspector.Inspect(credential.PrivateKey ?? "", credential.Passphrase).ShortName;
        }
        catch (SshKeyException)
        {
            name = "anahtar";
        }
        _keyTypes[credential] = name;
        return name;
    }

    // Keyed by the record itself: an edited credential is a new record and gets parsed again.
    private readonly Dictionary<VaultCredential, string> _keyTypes = [];

    /// <summary>Inserts or replaces a credential and saves the vault (fresh nonce, previous file kept as .bak).</summary>
    public async Task SaveCredentialAsync(VaultCredential credential)
    {
        ArgumentNullException.ThrowIfNull(credential);
        var session = _session ?? throw new InvalidOperationException("Kasa kilitli.");
        var list = session.Contents.Credentials.Where(c => c.Id != credential.Id).Append(credential)
            .OrderBy(c => c.Label, StringComparer.CurrentCultureIgnoreCase).ToList();
        await Task.Run(() => session.Save(session.Contents with { Credentials = list })).ConfigureAwait(true);
        CredentialsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>SSH host keys trusted on first use; empty while locked.</summary>
    public IReadOnlyList<KnownHost> KnownHosts => _session?.Contents.KnownHosts ?? [];

    public HostKeyVerdict VerifyHostKey(string host, int port, string algorithm, string fingerprint) =>
        Core.Vault.KnownHosts.Verify(KnownHosts, host, port, algorithm, fingerprint);

    /// <summary>Stores (or replaces) a trusted host key and saves the vault.</summary>
    public async Task TrustHostAsync(KnownHost host)
    {
        var session = _session ?? throw new InvalidOperationException("Kasa kilitli.");
        var hosts = Core.Vault.KnownHosts.Trust(session.Contents.KnownHosts, host);
        await Task.Run(() => session.Save(session.Contents with { KnownHosts = hosts })).ConfigureAwait(true);
    }

    public async Task DeleteCredentialAsync(Guid id)
    {
        var session = _session ?? throw new InvalidOperationException("Kasa kilitli.");
        var list = session.Contents.Credentials.Where(c => c.Id != id).ToList();
        await Task.Run(() => session.Save(session.Contents with { Credentials = list })).ConfigureAwait(true);
        CredentialsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Argon2id takes a noticeable moment, so key derivation runs off the UI thread.</summary>
    public async Task CreateAsync(string password)
    {
        var session = await Task.Run(() => VaultFile.Create(Path, password)).ConfigureAwait(true);
        SetSession(session);
    }

    /// <exception cref="VaultPasswordException">Wrong master password.</exception>
    /// <exception cref="VaultCorruptedException">The vault body is damaged.</exception>
    /// <exception cref="VaultFormatException">Not a vault, or an unsupported version.</exception>
    public async Task UnlockAsync(string password)
    {
        var session = await Task.Run(() => VaultFile.Open(Path, password)).ConfigureAwait(true);
        SetSession(session);
    }

    public void Lock() => SetSession(null);

    private void SetSession(VaultSession? session)
    {
        _keyTypes.Clear();
        _session?.Dispose();
        _session = session;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose() => _session?.Dispose();
}
