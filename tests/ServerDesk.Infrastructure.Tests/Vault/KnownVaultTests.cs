using ServerDesk.Core.Vault;
using ServerDesk.Infrastructure.Vault;

namespace ServerDesk.Infrastructure.Tests.Vault;

/// <summary>
/// TestData/v1-known.sdvault was created once on macOS and is committed. Opening it on every
/// platform proves the format is portable and that format v1 stays readable.
/// </summary>
public sealed class KnownVaultTests
{
    private const string KnownPassword = "Doğru at pil zımba!";

    private static string FixturePath => Path.Combine(AppContext.BaseDirectory, "TestData", "v1-known.sdvault");

    [Fact]
    public void KnownVault_OpensWithKnownPassword()
    {
        // Open a copy: a session may save, and the fixture must stay untouched.
        using var temp = new TempDirectory();
        var path = temp.File("known.sdvault");
        File.Copy(FixturePath, path);

        using var session = VaultFile.Open(path, KnownPassword);

        Assert.Equal(Guid.Parse("04ec9e44-c3e7-4365-b04e-99b7426612da"), session.VaultId);
        Assert.Equal(VaultKdfParameters.Minimum, session.Kdf);
        Assert.Empty(session.Contents.KnownHosts); // schema 1 fixture: no known hosts yet
        var at = new DateTimeOffset(2026, 10, 31, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(
            [
                new VaultCredential(Guid.Parse("6f1c2b0e-3d4a-4c5b-9e8f-0a1b2c3d4e5f"), CredentialKind.Password,
                    "prd-app-01 yönetici", "admin", "Şifre-ğüşıöç-123", null, null, at, at),
                new VaultCredential(Guid.Parse("a0b1c2d3-e4f5-4a6b-8c7d-9e0f1a2b3c4d"), CredentialKind.SshKey,
                    "deploy anahtarı", "deploy", null, "test-only-key-material", "anahtar-parolası", at, at),
            ],
            session.Contents.Credentials);
    }

    [Fact]
    public void KnownVault_RejectsWrongPassword()
    {
        Assert.Throws<VaultPasswordException>(() => VaultFile.Open(FixturePath, "doğru at pil zımba!"));
    }

    [Fact]
    public void KnownVault_Schema1_IsUpgradedToSchema2OnSave()
    {
        using var temp = new TempDirectory();
        var path = temp.File("known.sdvault");
        File.Copy(FixturePath, path);
        var host = new KnownHost("10.0.0.244", 22, "ssh-ed25519", "SHA256:abc", DateTimeOffset.UnixEpoch);

        using (var session = VaultFile.Open(path, KnownPassword))
            session.Save(session.Contents with { KnownHosts = [host] });

        using var reopened = VaultFile.Open(path, KnownPassword);
        Assert.Equal([host], reopened.Contents.KnownHosts);
        Assert.Equal(2, reopened.Contents.Credentials.Count);
    }
}
