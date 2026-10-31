using System.Text;
using ServerDesk.Core.Health;
using ServerDesk.Infrastructure.Health;

namespace ServerDesk.Infrastructure.Tests.Health;

/// <summary>The parts of the WinRM client that need no server (the protocol itself was proven by spikes/WinRmSpike).</summary>
public sealed class WinRmClientTests
{
    [Theory]
    [InlineData(@"ARDSISTEM\osman.arabaci", "osman.arabaci", "ARDSISTEM")]
    [InlineData("osman@ardsistem.com.tr", "osman@ardsistem.com.tr", "")]
    [InlineData("Administrator", "Administrator", "")]
    public void Credential_SplitsDomain(string input, string user, string domain)
    {
        var credential = WinRmClient.Credential(input, "x");
        Assert.Equal((user, domain), (credential.UserName, credential.Domain));
    }

    [Fact]
    public void Fault_ReadsWsManMessage()
    {
        const string xml = """
            <s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope"><s:Body><s:Fault><s:Reason><s:Text xml:lang="en-US">The WS-Management service cannot process the request.</s:Text></s:Reason>
            <s:Detail><f:WSManFault xmlns:f="http://schemas.microsoft.com/wbem/wsman/1/wsmanfault" Code="5"><f:Message>Access is denied. </f:Message></f:WSManFault></s:Detail></s:Fault></s:Body></s:Envelope>
            """;
        Assert.Equal("Access is denied.", WinRmClient.Fault(Encoding.UTF8.GetBytes(xml)));
        Assert.Equal("not xml", WinRmClient.Fault(Encoding.UTF8.GetBytes("not xml")));
    }

    [Fact]
    public void WindowsArguments_AreTheEncodedScript() =>
        Assert.Equal("powershell " + HealthScripts.WindowsArguments, HealthScripts.Windows);
}
