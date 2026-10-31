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
    [InlineData("other.local", 22, "ssh-ed25519")]
    [InlineData("web.example.local", 2222, "ssh-ed25519")]
    [InlineData("web.example.local", 22, "ecdsa-sha2-nistp256")]
    public void Verify_NoEntryForHostPortAndAlgorithm_IsUnknown(string host, int port, string algorithm)
    {
        Assert.Equal(HostKeyStatus.Unknown, KnownHosts.Verify([Web], host, port, algorithm, "SHA256:aaa").Status);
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
