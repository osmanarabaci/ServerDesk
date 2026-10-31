using ServerDesk.Core.Commands;

namespace ServerDesk.Core.Tests.Commands;

public sealed class CommandTemplateTests
{
    [Fact]
    public void Variables_InOrderWithoutDuplicates() =>
        Assert.Equal(["servis", "satır"], CommandTemplate.Variables("journalctl -u ${servis} -n ${satır} && echo ${servis} $HOME"));

    [Fact]
    public void Render_LeavesPlainWordsAndQuotesTheRest()
    {
        var rendered = CommandTemplate.Render("journalctl -u ${servis} -g ${ifade}",
            new Dictionary<string, string> { ["servis"] = "nginx.service", ["ifade"] = "it's a test" });

        Assert.Equal(@"journalctl -u nginx.service -g 'it'\''s a test'", rendered);
    }

    [Theory]
    [InlineData("x; rm -rf /", "'x; rm -rf /'")]
    [InlineData("$(reboot)", "'$(reboot)'")]
    [InlineData("`id`", "'`id`'")]
    [InlineData("a b", "'a b'")]
    [InlineData("10.0.0.1", "10.0.0.1")]
    public void Quote_NeutralizesShellSyntax(string value, string expected) => Assert.Equal(expected, CommandTemplate.Quote(value));

    [Fact]
    public void Render_MissingValue_Throws() =>
        Assert.Throws<ArgumentException>(() => CommandTemplate.Render("ping ${host}", new Dictionary<string, string>()));
}
