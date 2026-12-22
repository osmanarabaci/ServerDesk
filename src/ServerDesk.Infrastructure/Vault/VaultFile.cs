using System.Security.Cryptography;
using ServerDesk.Core.Vault;

namespace ServerDesk.Infrastructure.Vault;

/// <summary>Creates and opens vault files (format: docs/vault-format.md).</summary>
public static class VaultFile
{
    private const long MaxFileSize = 64L * 1024 * 1024;
    private const int BodyOffset = VaultHeader.Size + VaultCrypto.NonceSize;
    private const int MinFileSize = BodyOffset + VaultCrypto.TagSize;

    public static string BackupPath(string path) => path + ".bak";

    /// <summary>Creates an empty vault. Fails if <paramref name="path"/> already exists.</summary>
    public static VaultSession Create(string path, string password, VaultKdfParameters? kdf = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentException.ThrowIfNullOrEmpty(password);
        var parameters = kdf ?? VaultKdfParameters.Default;
        if (!parameters.IsAllowed) throw new ArgumentOutOfRangeException(nameof(kdf));
        if (File.Exists(path)) throw new IOException($"Kasa zaten var: {path}");

        var dek = RandomNumberGenerator.GetBytes(VaultCrypto.KeySize);
        var header = CreateHeader(password, parameters, dek, Guid.NewGuid());
        var session = new VaultSession(path, header, dek, VaultContents.Empty);
        try
        {
            session.Save(VaultContents.Empty);
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    /// <summary>Opens a vault. Throws <see cref="VaultPasswordException"/>, <see cref="VaultCorruptedException"/> or <see cref="VaultFormatException"/>.</summary>
    public static VaultSession Open(string path, string password) => Open(path, path, password);

    /// <summary>Opens the backup of <paramref name="path"/>; saving the session writes to <paramref name="path"/>.</summary>
    public static VaultSession OpenBackup(string path, string password) => Open(BackupPath(path), path, password);

    /// <summary>Where <see cref="RestoreBackup"/> keeps the damaged file.</summary>
    public static string DamagedPath(string path) => path + ".corrupt";

    /// <summary>
    /// Makes the backup the vault again. The backup is opened first, so a wrong password or a bad
    /// backup changes nothing; the damaged file is kept as <see cref="DamagedPath"/>.
    /// </summary>
    public static VaultSession RestoreBackup(string path, string password)
    {
        var session = OpenBackup(path, password);
        try
        {
            if (File.Exists(path)) File.Move(path, DamagedPath(path), overwrite: true);
            session.Save(session.Contents); // no file in place: the backup itself stays untouched
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    internal static VaultHeader CreateHeader(string password, VaultKdfParameters kdf, ReadOnlySpan<byte> dek, Guid vaultId)
    {
        var header = new VaultHeader
        {
            Kdf = kdf,
            Salt = RandomNumberGenerator.GetBytes(VaultCrypto.SaltSize),
            VaultId = vaultId,
            DekNonce = RandomNumberGenerator.GetBytes(VaultCrypto.NonceSize),
        };

        var kek = VaultCrypto.DeriveKek(password, header.Salt, kdf);
        try
        {
            Span<byte> headerBytes = stackalloc byte[VaultHeader.Size];
            header.Write(headerBytes);
            VaultCrypto.Encrypt(kek, header.DekNonce, dek, header.WrappedDek, header.DekTag,
                headerBytes[..VaultHeader.DekAadSize]);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }
        return header;
    }

    private static VaultSession Open(string source, string savePath, string password)
    {
        ArgumentException.ThrowIfNullOrEmpty(source);
        ArgumentException.ThrowIfNullOrEmpty(password);

        var info = new FileInfo(source);
        if (!info.Exists) throw new FileNotFoundException("Kasa dosyası bulunamadı.", source);
        if (info.Length > MaxFileSize) throw new VaultCorruptedException("Kasa dosyası beklenenden büyük.");

        var bytes = File.ReadAllBytes(source);
        if (bytes.Length < MinFileSize)
        {
            // Too short to hold a body: corrupted if it starts like a vault, otherwise not a vault.
            if (bytes.Length >= 8 && bytes.AsSpan(0, 8).SequenceEqual("SDVAULT\0"u8))
                throw new VaultCorruptedException("Kasa dosyası eksik.");
            throw new VaultFormatException("Bu dosya bir ServerDesk kasası değil.") { IsUnrecognized = true };
        }

        var header = VaultHeader.Read(bytes);
        var dek = new byte[VaultCrypto.KeySize];
        var kek = VaultCrypto.DeriveKek(password, header.Salt, header.Kdf);
        bool unwrapped;
        try
        {
            unwrapped = VaultCrypto.TryDecrypt(kek, header.DekNonce, header.WrappedDek, header.DekTag, dek,
                bytes.AsSpan(0, VaultHeader.DekAadSize));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }
        if (!unwrapped) throw new VaultPasswordException("Ana parola yanlış ya da kasa başlığı değiştirilmiş.");

        var nonce = bytes.AsSpan(VaultHeader.Size, VaultCrypto.NonceSize);
        var ciphertext = bytes.AsSpan(BodyOffset, bytes.Length - MinFileSize);
        var tag = bytes.AsSpan(bytes.Length - VaultCrypto.TagSize);
        var plaintext = new byte[ciphertext.Length];
        try
        {
            if (!VaultCrypto.TryDecrypt(dek, nonce, ciphertext, tag, plaintext, bytes.AsSpan(0, VaultHeader.Size)))
                throw new VaultCorruptedException("Kasa içeriği bozuk.");

            return new VaultSession(savePath, header, dek, VaultPayload.Deserialize(plaintext));
        }
        catch
        {
            CryptographicOperations.ZeroMemory(dek);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <summary>
    /// Writes <paramref name="data"/> to <c>path.tmp</c>, flushes it, then atomically replaces
    /// <paramref name="path"/> keeping the previous file as <see cref="BackupPath"/>.
    /// </summary>
    internal static void WriteAtomic(string path, ReadOnlySpan<byte> data)
    {
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var temporary = fullPath + ".tmp";

        var options = new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.WriteThrough,
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        using (var stream = new FileStream(temporary, options))
        {
            stream.Write(data);
            stream.Flush(flushToDisk: true);
        }

        if (File.Exists(fullPath))
            File.Replace(temporary, fullPath, BackupPath(fullPath), ignoreMetadataErrors: true);
        else
            File.Move(temporary, fullPath);
    }
}
