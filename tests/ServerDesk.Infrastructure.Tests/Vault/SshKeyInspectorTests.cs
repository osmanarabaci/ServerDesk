using ServerDesk.Infrastructure.Vault;

namespace ServerDesk.Infrastructure.Tests.Vault;

public sealed class SshKeyInspectorTests
{
    private static string Key(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", "keys", name));

    // Expected fingerprints come from `ssh-keygen -l -E sha256` on the matching .pub files.
    [Theory]
    [InlineData("test_ed25519", null, "ssh-ed25519", "SHA256:9m8Gu+aBcf3BZWBoqiiCmQ0qUVaZh3nkgdivLj15yqE")]
    [InlineData("test_ed25519_pp", "test-pp", "ssh-ed25519", "SHA256:7+CoeGSYV1c121mcvVr75ZGn7hGpSm7CPIBbKh03gTQ")]
    [InlineData("test_rsa_pem", null, "ssh-rsa", "SHA256:6xks+2Rak7xAIqncjih/pF4v3RyT76foNeBsjaSZ/vc")]
    public void Inspect_MatchesOpenSshFingerprint(string file, string? passphrase, string algorithm, string fingerprint)
    {
        var info = SshKeyInspector.Inspect(Key(file), passphrase);

        Assert.Equal(algorithm, info.Algorithm);
        Assert.Equal(fingerprint, info.Fingerprint);
    }

    [Fact]
    public void Inspect_ShortName_DropsSshPrefix()
    {
        Assert.Equal("ed25519", SshKeyInspector.Inspect(Key("test_ed25519"), null).ShortName);
    }

    [Fact]
    public void Inspect_EncryptedKeyWithoutPassphrase_AsksForIt()
    {
        var ex = Assert.Throws<SshKeyException>(() => SshKeyInspector.Inspect(Key("test_ed25519_pp"), null));
        Assert.Contains("passphrase", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Inspect_WrongPassphrase_Throws()
    {
        var ex = Assert.Throws<SshKeyException>(() => SshKeyInspector.Inspect(Key("test_ed25519_pp"), "wrong"));
        Assert.Contains("yanlış", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("test_ed25519.pub")]
    [InlineData("test_rsa_pem.pub")]
    public void Inspect_PublicKey_IsRejectedWithHint(string file)
    {
        var ex = Assert.Throws<SshKeyException>(() => SshKeyInspector.Inspect(Key(file), null));
        Assert.Contains("açık anahtar", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("merhaba dünya")]
    [InlineData("-----BEGIN OPENSSH PRIVATE KEY-----\nbozuk\n-----END OPENSSH PRIVATE KEY-----")]
    public void Inspect_Garbage_Throws(string text)
    {
        Assert.Throws<SshKeyException>(() => SshKeyInspector.Inspect(text, null));
    }
}
