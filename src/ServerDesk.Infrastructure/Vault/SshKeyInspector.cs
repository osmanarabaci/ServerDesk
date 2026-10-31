using System.Security.Cryptography;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace ServerDesk.Infrastructure.Vault;

/// <summary>Key type and OpenSSH-style SHA256 fingerprint of a private key.</summary>
public sealed record SshKeyInfo(string Algorithm, string Fingerprint)
{
    /// <summary>"ed25519", "rsa", "ecdsa-sha2-nistp256"… as shown next to profile names.</summary>
    public string ShortName => Algorithm.StartsWith("ssh-", StringComparison.Ordinal) ? Algorithm[4..] : Algorithm;
}

/// <summary>The private key text or passphrase is not usable; the message is shown to the user.</summary>
public sealed class SshKeyException : Exception
{
    public SshKeyException(string message)
        : base(message)
    {
    }

    public SshKeyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public SshKeyException()
    {
    }
}

/// <summary>
/// Parses a private key with SSH.NET (the library F2 connects with), so a key that is saved to the
/// vault is one that will actually load: format, passphrase and type are checked up front.
/// </summary>
public static class SshKeyInspector
{
    public const int MaxKeyLength = 64 * 1024;

    /// <exception cref="SshKeyException">Not a private key, unsupported, or wrong/missing passphrase.</exception>
    public static SshKeyInfo Inspect(string privateKey, string? passphrase)
    {
        ArgumentNullException.ThrowIfNull(privateKey);
        var text = privateKey.Trim();
        if (text.Length == 0) throw new SshKeyException("Özel anahtar boş.");
        if (text.Length > MaxKeyLength) throw new SshKeyException("Anahtar dosyası beklenenden büyük.");
        if (text.StartsWith("ssh-", StringComparison.Ordinal) || text.StartsWith("ecdsa-", StringComparison.Ordinal)
            || text.Contains("PUBLIC KEY", StringComparison.Ordinal))
            throw new SshKeyException("Bu bir açık anahtar (.pub). Özel anahtarı girin.");
        if (!text.Contains("PRIVATE KEY", StringComparison.Ordinal) && !text.StartsWith("PuTTY-User-Key-File", StringComparison.Ordinal))
            throw new SshKeyException("Tanınan bir özel anahtar biçimi değil (OpenSSH, PEM veya PuTTY).");

        try
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text + "\n"));
            using var key = string.IsNullOrEmpty(passphrase) ? new PrivateKeyFile(stream) : new PrivateKeyFile(stream, passphrase);

            // RSA keys list rsa-sha2-512/256 signatures first; they share the ssh-rsa public blob.
            var algorithm = key.HostKeyAlgorithms.FirstOrDefault(a => !a.Name.StartsWith("rsa-sha2", StringComparison.Ordinal))
                ?? key.HostKeyAlgorithms.First();
            var name = algorithm.Name.StartsWith("rsa-sha2", StringComparison.Ordinal) ? "ssh-rsa" : algorithm.Name;
            var fingerprint = "SHA256:" + Convert.ToBase64String(SHA256.HashData(algorithm.Data)).TrimEnd('=');
            return new SshKeyInfo(name, fingerprint);
        }
        catch (SshPassPhraseNullOrEmptyException ex)
        {
            throw new SshKeyException("Anahtar parola korumalı; passphrase girin.", ex);
        }
        catch (SshException ex) when (!string.IsNullOrEmpty(passphrase))
        {
            throw new SshKeyException("Passphrase yanlış ya da anahtar okunamadı.", ex);
        }
        catch (Exception ex) when (ex is SshException or FormatException or ArgumentException or InvalidOperationException
                                   or CryptographicException or NotSupportedException)
        {
            throw new SshKeyException("Anahtar okunamadı ya da desteklenmeyen bir tür.", ex);
        }
    }
}
