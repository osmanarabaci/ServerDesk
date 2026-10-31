using ServerDesk.Infrastructure.Rdp;

namespace ServerDesk.Infrastructure.Tests.Rdp;

/// <summary>The shim's crypto self-test against the FreeRDP it loads; skipped where the shim is not built.</summary>
public sealed class FreeRdpSelfTestTests
{
    [Fact]
    public void Md4AndRc4_ForNtlm_Work()
    {
        bool ok;
        try
        {
            ok = FreeRdpSession.SelfTest();
        }
        catch (DllNotFoundException)
        {
            Assert.Skip("The FreeRDP shim is not built on this platform.");
            return;
        }
        Assert.True(ok, "MD4/RC4 failed: OpenSSL's legacy provider was not found.");
    }
}
