using ServerDesk.Core.Vault;

namespace ServerDesk.Core.Tests.Vault;

public sealed class KnownHostsTests
{
    private static readonly DateTimeOffset At = new(2026, 10, 31, 12, 0, 0, TimeSpan.Zero);
    private static readonly KnownHost Web = new("web.example.local", 22, "ssh-ed25519", "SHA256:aaa", At);

    [Fact]
    public void Verify_SameKey_IsTrusted()
    {
        var verdict = KnownHosts.Verify([Web], "WEB.example.local", 22, "ssh-ed25519", "SHA256:aaa");

        Assert.Equal(HostKeyStatus.Trusted, verdict.Status);
    }

    [Fact]
    public void Verify_DifferentKey_IsChangedAndReportsPrevious()
    {
        var verdict = KnownHosts.Verify([Web], "web.example.local", 22, "ssh-ed25519", "SHA256:bbb");

        Assert.Equal(HostKeyStatus.Changed, verdict.Status);
        Assert.Equal(Web, verdict.Previous);
    }

    [Theory]
    [InlineData("other.local", 22)]
    [InlineData("web.example.local", 2222)]
    public void Verify_NoEntryForHostAndPort_IsUnknown(string host, int port)
    {
        Assert.Equal(HostKeyStatus.Unknown, KnownHosts.Verify([Web], host, port, "ssh-ed25519", "SHA256:aaa").Status);
    }

    [Fact]
    public void Verify_KeyOfAnotherTypeForTrustedHost_IsChanged()
    {
        // A MITM offering a different key type must not get the milder first-use prompt.
        var verdict = KnownHosts.Verify([Web], "web.example.local", 22, "ecdsa-sha2-nistp256", "SHA256:zzz");

        Assert.Equal(HostKeyStatus.Changed, verdict.Status);
        Assert.Equal(Web, verdict.Previous);
    }

    [Fact]
    public void Verify_SecondTrustedKeyType_IsTrusted()
    {
        var ecdsa = Web with { Algorithm = "ecdsa-sha2-nistp256", Fingerprint = "SHA256:ccc" };

        Assert.Equal(HostKeyStatus.Trusted, KnownHosts.Verify([Web, ecdsa], "web.example.local", 22, "ecdsa-sha2-nistp256", "SHA256:ccc").Status);
    }

    [Fact]
    public void Trust_ReplacesEntryForSameHostPortAndAlgorithm()
    {
        var updated = KnownHosts.Trust([Web], Web with { Host = "Web.Example.Local", Fingerprint = "SHA256:new" });

        var only = Assert.Single(updated);
        Assert.Equal("web.example.local", only.Host);
        Assert.Equal("SHA256:new", only.Fingerprint);
    }
}
