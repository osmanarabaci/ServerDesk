using System.Text.Json;
using System.Text.Json.Serialization;
using ServerDesk.Core.Vault;

namespace ServerDesk.Infrastructure.Vault;

/// <summary>
/// JSON shape of the decrypted vault body. Schema 2 added <c>knownHosts</c>; schema 1 bodies still
/// read (no known hosts) and are written back as schema 2.
/// </summary>
internal sealed record VaultPayload(int Schema, IReadOnlyList<VaultCredential> Credentials, IReadOnlyList<KnownHost>? KnownHosts)
{
    public const int CurrentSchema = 2;

    public static byte[] Serialize(VaultContents contents) =>
        JsonSerializer.SerializeToUtf8Bytes(
            new VaultPayload(CurrentSchema, contents.Credentials, contents.KnownHosts), VaultPayloadJsonContext.Default.VaultPayload);

    public static VaultContents Deserialize(ReadOnlySpan<byte> json)
    {
        VaultPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize(json, VaultPayloadJsonContext.Default.VaultPayload);
        }
        catch (JsonException ex)
        {
            throw new VaultCorruptedException("Kasa içeriği okunamadı.", ex);
        }

        if (payload is null)
            throw new VaultCorruptedException("Kasa içeriği boş.");
        if (payload.Schema is < 1 or > CurrentSchema)
            throw new VaultFormatException($"Kasa içerik şeması {payload.Schema} desteklenmiyor.");

        return new VaultContents(payload.Credentials ?? [], payload.KnownHosts ?? []);
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(VaultPayload))]
internal sealed partial class VaultPayloadJsonContext : JsonSerializerContext;
