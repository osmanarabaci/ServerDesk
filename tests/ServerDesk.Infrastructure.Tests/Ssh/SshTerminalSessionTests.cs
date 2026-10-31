using System.Net.Sockets;
using System.Text;
using ServerDesk.Infrastructure.Ssh;

namespace ServerDesk.Infrastructure.Tests.Ssh;

/// <summary>
/// Integration tests against the spike's OpenSSH container (spikes/TerminalSpike/docker,
/// 127.0.0.1:2222, user dev, gitignored key). Skipped when the container or key is missing.
/// </summary>
public sealed class SshTerminalSessionTests
{
    internal const string Host = "127.0.0.1";
    internal const int Port = 2222;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    internal static string? SpikeKeyPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var key = Path.Combine(dir.FullName, "spikes", "TerminalSpike", "docker", ".keys", "id_ed25519");
            if (File.Exists(key)) return key;
        }
        return null;
    }

    internal static string RequireServer()
    {
        var key = SpikeKeyPath();
        Assert.SkipWhen(key is null, "Spike SSH key not found (spikes/TerminalSpike/docker/.keys).");
        try
        {
            using var probe = new TcpClient();
            probe.Connect(Host, Port);
        }
        catch (SocketException)
        {
            Assert.Skip("SSH test container is not running on 127.0.0.1:2222.");
        }
        return key!;
    }

    private static SshTerminalSession Session(string key, Func<SshHostKey, Task<bool>>? trust = null) =>
        new(new SshTarget(Host, Port, "dev"), new SshAuth(null, File.ReadAllText(key), null), trust ?? (_ => Task.FromResult(true)));

    /// <summary>Drains output until <paramref name="text"/> appears or the timeout passes.</summary>
    private static async Task<string> ReadUntilAsync(SshTerminalSession session, string text, TimeSpan timeout)
    {
        var output = new StringBuilder();
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            while (session.TryDrain(64 * 1024) is { } chunk) output.Append(Encoding.UTF8.GetString(chunk));
            if (output.ToString().Contains(text, StringComparison.Ordinal)) break;
            await Task.Delay(50, Token);
        }
        return output.ToString();
    }

    [Fact]
    public async Task Connect_AskingHostKey_ReportsFingerprintAndRunsCommands()
    {
        var key = RequireServer();
        SshHostKey? asked = null;
        using var session = Session(key, hk =>
        {
            asked = hk;
            return Task.FromResult(true);
        });

        await session.ConnectAsync(100, 30, Token);
        session.Write("echo merhaba-ğüş; stty size\n");
        var output = await ReadUntilAsync(session, "30 100", TimeSpan.FromSeconds(10));

        Assert.NotNull(asked);
        Assert.StartsWith("SHA256:", asked.Fingerprint, StringComparison.Ordinal);
        Assert.Equal(asked, session.HostKey);
        Assert.Contains("merhaba-ğüş", output, StringComparison.Ordinal);
        Assert.Contains("30 100", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Resize_ChangesRemoteWindowSize()
    {
        var key = RequireServer();
        using var session = Session(key);
        await session.ConnectAsync(80, 24, Token);

        session.Resize(132, 40);
        await Task.Delay(200, Token);
        session.Write("stty size\n");

        Assert.Contains("40 132", await ReadUntilAsync(session, "40 132", TimeSpan.FromSeconds(10)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Connect_RejectedHostKey_Fails()
    {
        var key = RequireServer();
        using var session = Session(key, _ => Task.FromResult(false));

        var ex = await Assert.ThrowsAsync<SshSessionException>(() => session.ConnectAsync(80, 24, Token));
        Assert.Contains("host key", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Connect_WrongKey_FailsAuthentication()
    {
        RequireServer();
        var wrongKey = Path.Combine(AppContext.BaseDirectory, "TestData", "keys", "test_ed25519");
        using var session = new SshTerminalSession(new SshTarget(Host, Port, "dev"),
            new SshAuth(null, File.ReadAllText(wrongKey), null), _ => Task.FromResult(true));

        var ex = await Assert.ThrowsAsync<SshSessionException>(() => session.ConnectAsync(80, 24, Token));
        Assert.Contains("Kimlik doğrulama başarısız", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Exit_RaisesClosed()
    {
        var key = RequireServer();
        using var session = Session(key);
        var closed = new TaskCompletionSource<string>();
        session.Closed += reason => closed.TrySetResult(reason);
        await session.ConnectAsync(80, 24, Token);

        session.Write("exit\n");

        Assert.Equal("Oturum sonlandı.", await closed.Task.WaitAsync(TimeSpan.FromSeconds(10), Token));
    }

    [Fact]
    public async Task Connect_ClosedPort_ReportsUnreachable()
    {
        using var session = new SshTerminalSession(new SshTarget(Host, 1, "dev"), new SshAuth("x", null, null), _ => Task.FromResult(true));

        var ex = await Assert.ThrowsAsync<SshSessionException>(() => session.ConnectAsync(80, 24, Token));
        Assert.Contains("ulaşılamadı", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>Regression: the app crashed when a resize arrived after the remote shell had exited.</summary>
    [Fact]
    public async Task AfterRemoteExit_WriteAndResizeAreIgnored()
    {
        var key = RequireServer();
        using var session = Session(key);
        var closed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Closed += reason => closed.TrySetResult(reason);
        await session.ConnectAsync(80, 24, Token);

        session.Write("exit\n");
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);

        session.Resize(100, 30);
        session.Write("ls\n");
    }

}
