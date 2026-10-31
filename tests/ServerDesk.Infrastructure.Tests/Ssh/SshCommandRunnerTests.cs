using System.Text;
using ServerDesk.Infrastructure.Ssh;

namespace ServerDesk.Infrastructure.Tests.Ssh;

/// <summary>Command Center exec channel against the spike container (skipped when it is not running).</summary>
public sealed class SshCommandRunnerTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static Task<SshCommandResult> RunAsync(string key, string command, StringBuilder output, CancellationToken token) =>
        SshCommandRunner.RunAsync(new SshTarget(SshTerminalSessionTests.Host, SshTerminalSessionTests.Port, "dev"),
            new SshAuth(null, File.ReadAllText(key), null), _ => Task.FromResult(true), command,
            (text, isError) =>
            {
                lock (output) output.Append(isError ? "[err]" : "").Append(text);
            }, token);

    [Fact]
    public async Task Run_ReturnsOutputAndExitCode()
    {
        var key = SshTerminalSessionTests.RequireServer();
        var output = new StringBuilder();

        var result = await RunAsync(key, "printf 'merhaba ğüşİ\\n'; echo hata >&2; exit 3", output, Token);

        Assert.Equal(3, result.ExitCode);
        Assert.False(result.Cancelled);
        Assert.Contains("merhaba ğüşİ", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("[err]hata", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_Cancel_StopsLongCommand()
    {
        var key = SshTerminalSessionTests.RequireServer();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var output = new StringBuilder();

        var running = RunAsync(key, "echo basladi; sleep 30", output, cancel.Token);
        for (var i = 0; i < 100 && !output.ToString().Contains("basladi", StringComparison.Ordinal); i++) await Task.Delay(50, Token);
        var started = DateTime.UtcNow;
        await cancel.CancelAsync();
        var result = await running;

        Assert.True(result.Cancelled);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Run_RejectedHostKey_Throws()
    {
        var key = SshTerminalSessionTests.RequireServer();
        var ex = await Assert.ThrowsAsync<SshSessionException>(() => SshCommandRunner.RunAsync(
            new SshTarget(SshTerminalSessionTests.Host, SshTerminalSessionTests.Port, "dev"), new SshAuth(null, File.ReadAllText(key), null),
            _ => Task.FromResult(false), "true", (_, _) => { }, Token));
        Assert.Contains("host key", ex.Message, StringComparison.Ordinal);
    }
}
