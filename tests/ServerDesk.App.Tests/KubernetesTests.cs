using Avalonia.Headless.XUnit;
using ServerDesk.App.ViewModels;
using ServerDesk.Core.Inventory;
using ServerDesk.Infrastructure.Containers;
using ServerDesk.Infrastructure.Inventory;

namespace ServerDesk.App.Tests;

/// <summary>Kubernetes tab against the kind cluster (tests/docker/kind); skipped when the context is missing.</summary>
public sealed class KubernetesTests
{
    private const string ContextName = "kind-serverdesk-test";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task WaitAsync(Func<bool> done, int seconds = 30)
    {
        for (var i = 0; i < seconds * 20 && !done(); i++)
        {
            ShellHarness.Render();
            await Task.Delay(50, Token);
        }
        ShellHarness.Render();
        Assert.True(done(), "Timed out");
    }

    private static async Task<(ShellHarness App, KubernetesViewModel Kube)> StartAsync()
    {
        Assert.SkipWhen(KubeCluster.LoadContexts().Contexts.All(c => c.Name != ContextName), $"Kubernetes context {ContextName} not found.");
        var app = await ShellHarness.StartAsync();
        await app.Commands.ReloadAsync();
        app.Shell.Go(Page.Containers);
        app.Shell.Containers.Mode = app.Shell.Containers.Modes[0];
        var kube = app.Shell.Containers.Kubernetes;
        await WaitAsync(() => kube.Contexts.Count > 0);
        kube.SelectedContext = kube.Contexts.Single(c => c.Name == ContextName);
        await WaitAsync(() => kube.IsConnected && kube.Namespaces.Contains("sd-test"));
        kube.SelectedNamespace = "sd-test";
        await WaitAsync(() => kube.Pods.Any(p => p.Name.StartsWith("web-", StringComparison.Ordinal) && p.Pod.IsRunning), 120);
        return (app, kube);
    }

    [AvaloniaFact]
    public async Task PodsLogsDetails_AndEnvironmentIsRemembered()
    {
        var (app, kube) = await StartAsync();
        await using var _ = app;
        Assert.False(kube.IsProduction); // name rule: no prd/prod in kind-serverdesk-test

        kube.SelectedPod = kube.Pods.First(p => p.Name.StartsWith("web-", StringComparison.Ordinal) && p.Pod.IsRunning);
        await WaitAsync(() => kube.Logs.Contains("web satır", StringComparison.Ordinal) && kube.Deployment == "web");
        app.Snapshot("93-kubernetes");

        kube.Tab = kube.Tabs[1];
        await WaitAsync(() => kube.Details.Any(d => d.Key.StartsWith("Container", StringComparison.Ordinal)));
        Assert.DoesNotContain(kube.Details, d => d.Value.Contains("cok-gizli", StringComparison.Ordinal));

        kube.Environment = kube.Environments.Single(e => e.Value == ServerEnvironment.Staging);
        await WaitAsync(() => true);
        var saved = await new SqliteKubeContextRepository(app.Database).LoadAsync(Token);
        Assert.Equal(ServerEnvironment.Staging, saved[ContextName]);
    }

    [AvaloniaFact]
    public async Task Production_ScaleNeedsContextName_DeletePod_Terminal()
    {
        var (app, kube) = await StartAsync();
        await using var _ = app;
        kube.Environment = kube.Environments.Single(e => e.Value == ServerEnvironment.Production);
        Assert.True(kube.IsProduction);
        kube.SelectedPod = kube.Pods.First(p => p.Name.StartsWith("worker-", StringComparison.Ordinal));
        await WaitAsync(() => kube.Deployment == "worker");

        // Scale: the number first, then the Production confirmation with the context name.
        var scaling = kube.ScaleCommand.ExecuteAsync(null);
        await WaitAsync(() => app.Shell.Prompt is NamePromptViewModel);
        var number = (NamePromptViewModel)app.Shell.Prompt!;
        number.Name = "1";
        number.ConfirmCommand.Execute(null);
        Assert.Equal("Şu anki değerden farklı bir sayı yazın.", number.Error);
        number.Name = "2";
        number.ConfirmCommand.Execute(null);
        await WaitAsync(() => app.Shell.Prompt is CriticalConfirmViewModel);
        var confirm = (CriticalConfirmViewModel)app.Shell.Prompt!;
        Assert.True(confirm.RequireTyping);
        Assert.Contains("scale deployment/worker --replicas=2", confirm.Command, StringComparison.Ordinal);
        app.Snapshot("94-kubernetes-production-scale");
        confirm.Typed = ContextName;
        confirm.ConfirmCommand.Execute(null);
        await scaling;
        Assert.StartsWith("kubectl --context kind-serverdesk-test -n sd-test scale", app.Commands.Library.History[0].Command, StringComparison.Ordinal);
        Assert.True(app.Commands.Library.History[0].Confirmed);

        // Back to one replica directly (test cleanup).
        using (var cluster = KubeCluster.Connect(KubeCluster.LoadContexts().Contexts.Single(c => c.Name == ContextName)))
            await cluster.ScaleAsync("sd-test", "worker", 1, Token);

        // Delete pod: cancelled on the confirmation, nothing happens.
        kube.SelectedPod = kube.Pods.First(p => p.Name.StartsWith("worker-", StringComparison.Ordinal));
        var deleting = kube.DeletePodCommand.ExecuteAsync(null);
        Assert.IsType<CriticalConfirmViewModel>(app.Shell.Prompt);
        app.Shell.DismissCommand.Execute(null);
        await deleting;
        Assert.Single(app.Commands.Library.History);

        kube.OpenTerminalCommand.Execute(null);
        Assert.Equal(Page.Terminal, app.Shell.CurrentPage);
        var session = Assert.IsType<TerminalSessionViewModel>(app.Shell.Terminal.Active);
        Assert.Equal("K8s", session.Kind);
        Assert.True(session.IsProduction);
        Assert.NotNull(session.InputGuard);
        Assert.False(session.IsSaveOffered);
    }
}
