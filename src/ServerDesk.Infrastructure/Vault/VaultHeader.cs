using System.Buffers.Binary;

namespace ServerDesk.Infrastructure.Vault;

/// <summary>The 115-byte vault header. Layout: docs/vault-format.md.</summary>
internal sealed class VaultHeader
{
    public const int Size = 115;

    /// <summary>Header bytes authenticated when wrapping the DEK (everything before dek_nonce).</summary>
    public const int DekAadSize = 55;

    public const ushort CurrentFormatVersion = 1;
    public const byte KdfArgon2id = 1;

    private static ReadOnlySpan<byte> Magic => "SDVAULT\0"u8;

    private const int VersionOffset = 8;
    private const int KdfOffset = 10;
    private const int MemoryOffset = 11;
    private const int IterationsOffset = 15;
    private const int ParallelismOffset = 19;
    private const int SaltOffset = 23;
    private const int VaultIdOffset = 39;
    private const int DekNonceOffset = 55;
    private const int WrappedDekOffset = 67;
    private const int DekTagOffset = 99;

    public required VaultKdfParameters Kdf { get; init; }

    public required byte[] Salt { get; init; }

    public required Guid VaultId { get; init; }

    public required byte[] DekNonce { get; init; }

    public byte[] WrappedDek { get; } = new byte[VaultCrypto.KeySize];

    public byte[] DekTag { get; } = new byte[VaultCrypto.TagSize];

    /// <summary>Writes the header. <see cref="WrappedDek"/> and <see cref="DekTag"/> must be set already.</summary>
    public void Write(Span<byte> destination)
    {
        Magic.CopyTo(destination);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[VersionOffset..], CurrentFormatVersion);
        destination[KdfOffset] = KdfArgon2id;
        BinaryPrimitives.WriteUInt32LittleEndian(destination[MemoryOffset..], Kdf.MemoryKiB);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[IterationsOffset..], Kdf.Iterations);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[ParallelismOffset..], Kdf.Parallelism);
        Salt.CopyTo(destination[SaltOffset..]);
        VaultId.TryWriteBytes(destination[VaultIdOffset..]);
        DekNonce.CopyTo(destination[DekNonceOffset..]);
        WrappedDek.CopyTo(destination[WrappedDekOffset..]);
        DekTag.CopyTo(destination[DekTagOffset..]);
    }

    /// <summary>Parses and validates the header; throws <see cref="VaultFormatException"/> when it is not acceptable.</summary>
    public static VaultHeader Read(ReadOnlySpan<byte> source)
    {
        if (source.Length < Size || !source[..Magic.Length].SequenceEqual(Magic))
            throw new VaultFormatException("Bu dosya bir ServerDesk kasası değil.") { IsUnrecognized = true };

        var version = BinaryPrimitives.ReadUInt16LittleEndian(source[VersionOffset..]);
        if (version != CurrentFormatVersion)
            throw new VaultFormatException($"Kasa biçim sürümü {version} desteklenmiyor.");

        if (source[KdfOffset] != KdfArgon2id)
            throw new VaultFormatException($"Anahtar türetme yöntemi {source[KdfOffset]} desteklenmiyor.");

        var kdf = new VaultKdfParameters(
            BinaryPrimitives.ReadUInt32LittleEndian(source[MemoryOffset..]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[IterationsOffset..]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[ParallelismOffset..]));
        if (!kdf.IsAllowed)
            throw new VaultFormatException("Kasanın anahtar türetme parametreleri kabul edilebilir sınırların dışında.");

        var header = new VaultHeader
        {
            Kdf = kdf,
            Salt = source.Slice(SaltOffset, VaultCrypto.SaltSize).ToArray(),
            VaultId = new Guid(source.Slice(VaultIdOffset, 16)),
            DekNonce = source.Slice(DekNonceOffset, VaultCrypto.NonceSize).ToArray(),
        };
        source.Slice(WrappedDekOffset, VaultCrypto.KeySize).CopyTo(header.WrappedDek);
        source.Slice(DekTagOffset, VaultCrypto.TagSize).CopyTo(header.DekTag);
        return header;
    }
}
