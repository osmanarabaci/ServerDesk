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

    /// <summary>A vault, or only its backup, is on disk; a new one must not be created over either.</summary>
    public bool Exists => File.Exists(Path) || HasBackup;

    public bool HasBackup => File.Exists(VaultFile.BackupPath(Path));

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

    private readonly SemaphoreSlim _saving = new(1, 1);

    /// <summary>
    /// Saves one at a time, each change on top of the previous one: a host key trusted while a
    /// credential is being saved must not undo it.
    /// </summary>
    private async Task SaveAsync(Func<VaultContents, VaultContents> change)
    {
        var session = _session ?? throw new InvalidOperationException("Kasa kilitli.");
        await _saving.WaitAsync().ConfigureAwait(true);
        try
        {
            await Task.Run(() => session.Save(change(session.Contents))).ConfigureAwait(true);
        }
        finally
        {
            _saving.Release();
        }
    }

    /// <summary>Inserts or replaces a credential and saves the vault (fresh nonce, previous file kept as .bak).</summary>
    public async Task SaveCredentialAsync(VaultCredential credential)
    {
        ArgumentNullException.ThrowIfNull(credential);
        await SaveAsync(contents => contents with
        {
            Credentials = contents.Credentials.Where(c => c.Id != credential.Id).Append(credential)
                .OrderBy(c => c.Label, StringComparer.CurrentCultureIgnoreCase).ToList(),
        }).ConfigureAwait(true);
        CredentialsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>SSH host keys trusted on first use; empty while locked.</summary>
    public IReadOnlyList<KnownHost> KnownHosts => _session?.Contents.KnownHosts ?? [];

    public HostKeyVerdict VerifyHostKey(string host, int port, string algorithm, string fingerprint) =>
        Core.Vault.KnownHosts.Verify(KnownHosts, host, port, algorithm, fingerprint);

    /// <summary>Stores (or replaces) a trusted host key and saves the vault.</summary>
    public Task TrustHostAsync(KnownHost host) =>
        SaveAsync(contents => contents with { KnownHosts = Core.Vault.KnownHosts.Trust(contents.KnownHosts, host) });

    public async Task DeleteCredentialAsync(Guid id)
    {
        await SaveAsync(contents => contents with { Credentials = contents.Credentials.Where(c => c.Id != id).ToList() }).ConfigureAwait(true);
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
        // Only the backup is left (the vault file was deleted or lost): put it back.
        var session = await Task.Run(() => File.Exists(Path) ? VaultFile.Open(Path, password) : VaultFile.RestoreBackup(Path, password)).ConfigureAwait(true);
        SetSession(session);
    }

    /// <summary>Unlocks the previous save after the vault file was found damaged; the damaged file is kept next to it.</summary>
    /// <exception cref="VaultPasswordException">Wrong master password (of the backup).</exception>
    public async Task RestoreBackupAsync(string password)
    {
        var session = await Task.Run(() => VaultFile.RestoreBackup(Path, password)).ConfigureAwait(true);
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

    public void Dispose()
    {
        _session?.Dispose();
        _saving.Dispose();
    }
}
