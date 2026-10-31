using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using ServerDesk.Infrastructure.Containers;
using ServerDesk.Infrastructure.Ssh;

namespace ServerDesk.Infrastructure.Tests.Containers;

/// <summary>
/// Against tests/docker/docker-ssh (127.0.0.1:2223; docker only through passwordless sudo). Each
/// test makes its own container with this machine's docker CLI. Skipped when the target is missing.
/// </summary>
public sealed class DockerHostTests : IAsyncLifetime
{
    private readonly string _name = "sd-docker-test-" + Guid.NewGuid().ToString("N")[..8];
    private DockerHost? _host;
    private bool _created;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private DockerHost Host => _host!;

    internal static string? KeyPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var key = Path.Combine(dir.FullName, "tests", "docker", "docker-ssh", ".keys", "id_ed25519");
            if (File.Exists(key)) return key;
        }
        return null;
    }

    internal static async Task<string> RequireAsync()
    {
        var key = KeyPath();
        Assert.SkipWhen(key is null, "tests/docker/docker-ssh/.keys not found.");
        try
        {
            using var probe = new TcpClient();
            await probe.ConnectAsync("127.0.0.1", 2223, Token);
        }
        catch (SocketException)
        {
            Assert.Skip("Docker SSH test target is not running on 127.0.0.1:2223.");
        }
        return key!;
    }

    internal static Task<DockerHost> ConnectAsync(string key, Func<SshHostKey, Task<bool>>? verify = null) =>
        DockerHost.ConnectAsync(new SshTarget("127.0.0.1", 2223, "dev"), new SshAuth(null, File.ReadAllText(key), null),
            verify ?? (_ => Task.FromResult(true)), Token);

    /// <summary>Runs this machine's docker CLI (test setup only).</summary>
    internal static async Task<string> LocalDockerAsync(params string[] args)
    {
        var start = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync(Token);
        await process.WaitForExitAsync(Token);
        return output.Trim();
    }

    public async ValueTask InitializeAsync()
    {
        var key = await RequireAsync();
        _created = true;
        await LocalDockerAsync("run", "-d", "--name", _name, "-e", "SECRET=cok-gizli-deger", "--label", "serverdesk-test=1",
            "alpine:3.22", "sh", "-c", "i=0; while true; do i=$((i+1)); echo \"satır $i ğüş\"; sleep 0.2; done");
        _host = await ConnectAsync(key);
    }

    public async ValueTask DisposeAsync()
    {
        _host?.Dispose();
        if (_created) await LocalDockerAsync("rm", "-f", _name); // nothing to remove when the test was skipped
    }

    [Fact]
    public async Task Connect_FallsBackToPasswordlessSudo()
    {
        Assert.True(Host.UsesSudo);
        Assert.Matches(@"^\d+\.\d+", Host.ServerVersion);
        Assert.StartsWith("sudo -n docker exec -it", Host.ExecCommand(_name), StringComparison.Ordinal);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task List_ShowsTheContainer()
    {
        var container = Assert.Single(await Host.ListAsync(Token), c => c.Name == _name);

        Assert.Equal("running", container.State);
        Assert.True(container.IsRunning);
        Assert.Equal("alpine:3.22", container.Image);
        Assert.Equal(12, container.ShortId.Length);
    }

    [Fact]
    public async Task Inspect_HidesEnvironmentValues()
    {
        var details = await Host.InspectAsync(_name, Token);

        Assert.Equal(_name, details.Single(d => d.Key == "Ad").Value);
        var env = details.Single(d => d.Key == "Ortam değişkenleri").Value;
        Assert.Contains("SECRET", env, StringComparison.Ordinal);
        Assert.DoesNotContain("cok-gizli-deger", string.Join("\n", details.Select(d => d.Value)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Logs_TailAndFollow()
    {
        await Task.Delay(1200, Token);
        var tail = await Host.LogsAsync(_name, 3, Token);
        Assert.Equal(3, tail.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Contains("ğüş", tail, StringComparison.Ordinal);

        var followed = new StringBuilder();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        cancel.CancelAfter(TimeSpan.FromSeconds(1.5));
        await Host.FollowLogsAsync(_name, text =>
        {
            lock (followed) followed.Append(text);
        }, cancel.Token);
        Assert.Contains("satır", followed.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Actions_StopStartRestartRemove()
    {
        async Task<string?> State() => (await Host.ListAsync(Token)).SingleOrDefault(c => c.Name == _name)?.State;

        await Host.ActAsync(_name, DockerAction.Stop, Token);
        Assert.Equal("exited", await State());
        await Host.ActAsync(_name, DockerAction.Start, Token);
        Assert.Equal("running", await State());
        await Host.ActAsync(_name, DockerAction.Restart, Token);
        Assert.Equal("running", await State());

        var ex = await Assert.ThrowsAsync<DockerException>(() => Host.ActAsync(_name, DockerAction.Remove, Token));
        Assert.Contains("stop", ex.Message, StringComparison.OrdinalIgnoreCase); // running containers are not removed
        await Host.ActAsync(_name, DockerAction.Stop, Token);
        await Host.ActAsync(_name, DockerAction.Remove, Token);
        Assert.Null(await State());
    }

    [Fact]
    public async Task Names_AreQuoted()
    {
        var ex = await Assert.ThrowsAsync<DockerException>(() => Host.ActAsync("x; touch /tmp/pwned", DockerAction.Stop, Token));
        Assert.Contains("x; touch /tmp/pwned", ex.Message, StringComparison.Ordinal); // docker saw it as one name
    }

    [Fact]
    public async Task Connect_WithoutAnyDockerRights_IsPermissionDenied()
    {
        var key = await RequireAsync();
        var ex = await Assert.ThrowsAsync<DockerException>(() => DockerHost.ConnectAsync(new SshTarget("127.0.0.1", 2223, "nodocker"),
            new SshAuth(null, File.ReadAllText(key), null), _ => Task.FromResult(true), Token));

        Assert.True(ex.PermissionDenied);
        Assert.Contains("erişim izni yok", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseList_SkipsNoise() =>
        Assert.Single(DockerHost.ParseList("WARNING: something\n{\"ID\":\"abc\",\"Names\":\"web\",\"Image\":\"nginx\",\"State\":\"running\",\"Status\":\"Up\",\"Ports\":\"\",\"RunningFor\":\"1 hour\"}\n"));
}
