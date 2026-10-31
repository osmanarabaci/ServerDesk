using ServerDesk.Infrastructure.Vault;

namespace ServerDesk.Infrastructure.Tests.Vault;

public sealed class VaultCryptoTests
{
    private static readonly byte[] Salt = Convert.FromHexString("000102030405060708090a0b0c0d0e0f");

    // Reference values from an independent implementation (Node.js 26 crypto.argon2Sync / OpenSSL):
    // argon2id, message = UTF-8("doğru at pil zımba"), nonce = Salt, parallelism 1, tagLength 32.
    // They also pin MemorySize to KiB: a unit mix-up would change the output.
    [Theory]
    [InlineData(65536u, 3u, "69701634c4b41aa28ac4c988f6f99b891fc6bb451090bfdc6c0d357b2a431207")]
    [InlineData(19456u, 2u, "c0743ad3b64028ccb694440c8c63460c0db147c2f2d5a593c7349ffed61f6a50")]
    public void DeriveKek_MatchesIndependentArgon2idImplementation(uint memoryKiB, uint iterations, string expectedHex)
    {
        var kek = VaultCrypto.DeriveKek("doğru at pil zımba", Salt, new VaultKdfParameters(memoryKiB, iterations, 1));

        Assert.Equal(expectedHex, Convert.ToHexStringLower(kek));
    }

    [Fact]
    public void DeriveKek_NormalizesPasswordToNfc()
    {
        // "ğ" precomposed (U+011F) vs decomposed (g + U+0306), as macOS may produce.
        var composed = VaultCrypto.DeriveKek("dağ", Salt, VaultKdfParameters.Minimum);
        var decomposed = VaultCrypto.DeriveKek("dağ", Salt, VaultKdfParameters.Minimum);

        Assert.Equal(composed, decomposed);
    }

    [Fact]
    public void TryDecrypt_WithWrongKey_ReturnsFalseAndClearsOutput()
    {
        var key = new byte[32];
        var nonce = new byte[12];
        var plaintext = "gizli"u8.ToArray();
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        VaultCrypto.Encrypt(key, nonce, plaintext, ciphertext, tag, []);

        var wrongKey = new byte[32];
        wrongKey[0] = 1;
        var output = new byte[plaintext.Length];

        Assert.False(VaultCrypto.TryDecrypt(wrongKey, nonce, ciphertext, tag, output, []));
        Assert.All(output, b => Assert.Equal(0, b));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Payload_ReadsSupportedSchemas(int schema)
    {
        var json = System.Text.Encoding.UTF8.GetBytes($$"""{"schema":{{schema}},"credentials":[]}""");

        var contents = VaultPayload.Deserialize(json);

        Assert.Empty(contents.Credentials);
        Assert.Empty(contents.KnownHosts);
    }

    [Fact]
    public void Payload_RejectsNewerSchema()
    {
        var json = """{"schema":3,"credentials":[],"knownHosts":[]}"""u8.ToArray();

        Assert.Throws<VaultFormatException>(() => VaultPayload.Deserialize(json));
    }
}
