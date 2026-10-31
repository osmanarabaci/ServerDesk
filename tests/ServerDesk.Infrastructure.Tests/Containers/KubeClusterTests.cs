using System.Text;
using ServerDesk.Infrastructure.Containers;

namespace ServerDesk.Infrastructure.Tests.Containers;

/// <summary>
/// Against the kind cluster from tests/docker/kind (context kind-serverdesk-test, namespace sd-test).
/// Skipped when the context is missing.
/// </summary>
public sealed class KubeClusterTests : IDisposable
{
    internal const string ContextName = "kind-serverdesk-test";
    internal const string Namespace = "sd-test";

    private readonly KubeCluster? _cluster;

    public KubeClusterTests()
    {
        var context = KubeCluster.LoadContexts().Contexts.FirstOrDefault(c => c.Name == ContextName);
        if (context is not null) _cluster = KubeCluster.Connect(context);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private KubeCluster Cluster
    {
        get
        {
            Assert.SkipWhen(_cluster is null, $"Kubernetes context {ContextName} not found (tests/docker/kind).");
            return _cluster!;
        }
    }

    /// <summary>A running pod of the deployment (waits for one after restarts).</summary>
    private async Task<KubePod> RunningPodAsync(string app)
    {
        for (var i = 0; i < 120; i++)
        {
            var pod = (await Cluster.PodsAsync(Namespace, Token)).FirstOrDefault(p => p.Name.StartsWith(app + "-", StringComparison.Ordinal) && p.IsRunning);
            if (pod is not null) return pod;
            await Task.Delay(1000, Token);
        }
        throw new TimeoutException($"No running {app} pod.");
    }

    [Fact]
    public async Task Contexts_NamespacesAndPods()
    {
        var cluster = Cluster; // skips without the test cluster, before any assertion
        Assert.Contains(KubeCluster.LoadContexts().Contexts, c => c.Name == ContextName);
        Assert.Matches(@"^v\d+\.\d+", await cluster.ServerVersionAsync(Token));
        Assert.Contains(Namespace, await Cluster.NamespacesAsync(Token));

        var pod = await RunningPodAsync("web");
        Assert.Equal("1/1", pod.Ready);
        Assert.Equal(["web"], pod.Containers);
        Assert.NotEqual("—", pod.Node);
    }

    [Fact]
    public async Task Logs_TailAndFollow()
    {
        var pod = await RunningPodAsync("web");
        await Task.Delay(2000, Token);

        var tail = await Cluster.LogsAsync(Namespace, pod.Name, null, 3, Token);
        Assert.Equal(3, tail.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Contains("ğüş", tail, StringComparison.Ordinal);

        var followed = new StringBuilder();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        cancel.CancelAfter(TimeSpan.FromSeconds(2.5));
        await Cluster.FollowLogsAsync(Namespace, pod.Name, null, text =>
        {
            lock (followed) followed.Append(text);
        }, cancel.Token);
        Assert.Contains("web satır", followed.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Describe_HidesEnvironmentValues_FindsDeployment()
    {
        var pod = await RunningPodAsync("web");

        var details = await Cluster.DescribeAsync(Namespace, pod.Name, Token);
        var text = string.Join("\n", details.Select(d => $"{d.Key}: {d.Value}"));
        Assert.Contains("API_TOKEN", text, StringComparison.Ordinal);
        Assert.DoesNotContain("cok-gizli", text, StringComparison.Ordinal);
        Assert.Contains(details, d => d.Key == "Sahibi" && d.Value.StartsWith("ReplicaSet/web-", StringComparison.Ordinal));

        Assert.Equal("web", await Cluster.DeploymentOfAsync(Namespace, pod.Name, Token));
    }

    [Fact]
    public async Task Worker_ScaleRestartDelete()
    {
        await Cluster.ScaleAsync(Namespace, "worker", 2, Token);
        Assert.Equal(2, await Cluster.ReplicasAsync(Namespace, "worker", Token));
        await Cluster.ScaleAsync(Namespace, "worker", 1, Token);
        Assert.Equal(1, await Cluster.ReplicasAsync(Namespace, "worker", Token));

        var before = await RunningPodAsync("worker");
        await Cluster.DeletePodAsync(Namespace, before.Name, Token);
        await Cluster.RolloutRestartAsync(Namespace, "worker", Token);
        var after = await RunningPodAsync("worker");
        for (var i = 0; i < 60 && after.Name == before.Name; i++)
        {
            await Task.Delay(1000, Token);
            after = await RunningPodAsync("worker");
        }
        Assert.NotEqual(before.Name, after.Name);
    }

    [Fact]
    public async Task Errors_AreFriendly()
    {
        var cluster = Cluster; // outside the lambda, so a missing cluster skips instead of failing the assertion
        var ex = await Assert.ThrowsAsync<KubeException>(() => cluster.LogsAsync(Namespace, "yok-boyle-bir-pod", null, 10, Token));
        Assert.StartsWith("Loglar alınamadı", ex.Message, StringComparison.Ordinal);
        Assert.Contains("not found", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Exec_RunsInteractiveShell()
    {
        var pod = await RunningPodAsync("web");
        using var exec = new KubeExecSession(Cluster, Namespace, pod.Name, null);
        await exec.ConnectAsync(100, 30, Token);
        var output = new StringBuilder();
        async Task ReadUntilAsync(Func<string, bool> done)
        {
            for (var i = 0; i < 300 && !done(output.ToString()); i++)
            {
                while (exec.TryDrain(64 * 1024) is { } chunk) output.Append(Encoding.UTF8.GetString(chunk));
                await Task.Delay(50, Token);
            }
        }

        // The prompt first: by then the shell runs on the TTY and the resize has been applied.
        await ReadUntilAsync(text => text.Length > 0);
        exec.Write("echo merhaba-$((40+2)); stty size\n");
        await ReadUntilAsync(text => text.Contains("30 100", StringComparison.Ordinal));

        Assert.Contains("merhaba-42", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("30 100", output.ToString(), StringComparison.Ordinal); // the resize channel set the TTY size
    }

    public void Dispose() => _cluster?.Dispose();
}
