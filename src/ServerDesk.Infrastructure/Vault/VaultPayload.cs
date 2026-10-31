using System.Text.Json;
using System.Text.Json.Serialization;
using ServerDesk.Core.Vault;

namespace ServerDesk.Infrastructure.Vault;

/// <summary>JSON shape of the decrypted vault body (schema 1).</summary>
internal sealed record VaultPayload(int Schema, IReadOnlyList<VaultCredential> Credentials)
{
    public const int CurrentSchema = 1;

    public static byte[] Serialize(VaultContents contents) =>
        JsonSerializer.SerializeToUtf8Bytes(
            new VaultPayload(CurrentSchema, contents.Credentials), VaultPayloadJsonContext.Default.VaultPayload);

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
        if (payload.Schema != CurrentSchema)
            throw new VaultFormatException($"Kasa içerik şeması {payload.Schema} desteklenmiyor.");

        return new VaultContents(payload.Credentials ?? []);
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(VaultPayload))]
internal sealed partial class VaultPayloadJsonContext : JsonSerializerContext;
