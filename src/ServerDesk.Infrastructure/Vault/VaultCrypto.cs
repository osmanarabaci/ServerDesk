using System.Security.Cryptography;
using System.Text;
using NSec.Cryptography;

namespace ServerDesk.Infrastructure.Vault;

/// <summary>Argon2id key derivation (libsodium via NSec) and AES-256-GCM (BCL).</summary>
internal static class VaultCrypto
{
    public const int KeySize = 32;
    public const int NonceSize = 12;
    public const int TagSize = 16;
    public const int SaltSize = 16;

    /// <summary>Derives the key-encryption key. The password is NFC-normalized, then UTF-8 encoded.</summary>
    public static byte[] DeriveKek(string password, ReadOnlySpan<byte> salt, VaultKdfParameters kdf)
    {
        ArgumentNullException.ThrowIfNull(password);

        var parameters = new Argon2Parameters
        {
            DegreeOfParallelism = (int)kdf.Parallelism,
            MemorySize = kdf.MemoryKiB,
            NumberOfPasses = kdf.Iterations,
        };
        var algorithm = PasswordBasedKeyDerivationAlgorithm.Argon2id(in parameters);

        var passwordBytes = Encoding.UTF8.GetBytes(password.Normalize(NormalizationForm.FormC));
        try
        {
            return algorithm.DeriveBytes(passwordBytes, salt, KeySize);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
        }
    }

    /// <summary>Writes nonce-less ciphertext and tag for <paramref name="plaintext"/>.</summary>
    public static void Encrypt(
        ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plaintext,
        Span<byte> ciphertext, Span<byte> tag, ReadOnlySpan<byte> associatedData)
    {
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);
    }

    /// <summary>Returns false when authentication fails (wrong key or altered data).</summary>
    public static bool TryDecrypt(
        ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> ciphertext,
        ReadOnlySpan<byte> tag, Span<byte> plaintext, ReadOnlySpan<byte> associatedData)
    {
        using var aes = new AesGcm(key, TagSize);
        try
        {
            aes.Decrypt(nonce, ciphertext, tag, plaintext, associatedData);
            return true;
        }
        catch (AuthenticationTagMismatchException)
        {
            CryptographicOperations.ZeroMemory(plaintext);
            return false;
        }
    }
}
