using System.Security.Cryptography;
using ServerDesk.Core.Vault;

namespace ServerDesk.Infrastructure.Vault;

/// <summary>
/// An unlocked vault. Holds the data-encryption key until disposed; dispose it to lock the vault.
/// Saving and disposing exclude each other: locking waits for a running save, which would otherwise
/// encrypt the file with a key that is being zeroed.
/// </summary>
public sealed class VaultSession : IDisposable
{
    private readonly Lock _gate = new();
    private readonly byte[] _dek;
    private VaultHeader _header;
    private bool _disposed;

    internal VaultSession(string path, VaultHeader header, byte[] dek, VaultContents contents)
    {
        Path = path;
        _header = header;
        _dek = dek;
        Contents = contents;
    }

    /// <summary>The file saves go to.</summary>
    public string Path { get; }

    public Guid VaultId => _header.VaultId;

    public VaultKdfParameters Kdf => _header.Kdf;

    public VaultContents Contents { get; private set; }

    /// <summary>Encrypts <paramref name="contents"/> with a fresh nonce and replaces the file atomically.</summary>
    public void Save(VaultContents contents)
    {
        ArgumentNullException.ThrowIfNull(contents);
        lock (_gate) SaveCore(contents);
    }

    private void SaveCore(VaultContents contents)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var plaintext = VaultPayload.Serialize(contents);
        var file = new byte[VaultHeader.Size + VaultCrypto.NonceSize + plaintext.Length + VaultCrypto.TagSize];
        try
        {
            _header.Write(file);
            var nonce = file.AsSpan(VaultHeader.Size, VaultCrypto.NonceSize);
            RandomNumberGenerator.Fill(nonce);
            VaultCrypto.Encrypt(_dek, nonce, plaintext,
                file.AsSpan(VaultHeader.Size + VaultCrypto.NonceSize, plaintext.Length),
                file.AsSpan(file.Length - VaultCrypto.TagSize),
                file.AsSpan(0, VaultHeader.Size));

            VaultFile.WriteAtomic(Path, file);
            Contents = contents;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <summary>
    /// Re-wraps the data key under <paramref name="newPassword"/> (new salt, optionally new KDF
    /// parameters) and saves. The previous file becomes the backup.
    /// </summary>
    public void ChangePassword(string newPassword, VaultKdfParameters? kdf = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(newPassword);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var parameters = kdf ?? _header.Kdf;
            if (!parameters.IsAllowed) throw new ArgumentOutOfRangeException(nameof(kdf));

            var previous = _header;
            _header = VaultFile.CreateHeader(newPassword, parameters, _dek, previous.VaultId);
            try
            {
                SaveCore(Contents);
            }
            catch
            {
                _header = previous;
                throw;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            CryptographicOperations.ZeroMemory(_dek);
            _disposed = true;
        }
    }
}
