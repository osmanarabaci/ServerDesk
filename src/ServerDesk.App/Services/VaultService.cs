using ServerDesk.Core;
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

    public int CredentialCount => _session?.Contents.Credentials.Count ?? 0;

    public event EventHandler? StateChanged;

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
        _session?.Dispose();
        _session = session;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose() => _session?.Dispose();
}
