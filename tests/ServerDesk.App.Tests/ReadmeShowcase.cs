using System.Reflection;
using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using ServerDesk.App.ViewModels;
using ServerDesk.Core.Health;
using ServerDesk.Infrastructure.Containers;
using ServerDesk.Infrastructure.Inventory;

namespace ServerDesk.App.Tests;

/// <summary>
/// The README screenshots, light and dark, from made-up data only: no local containers, kubeconfig
/// contexts or real hosts reach the images. Runs only from build/readme/make-readme-images.sh, which
/// sets SERVERDESK_README_OUT; skipped in normal test runs.
/// </summary>
public sealed class ReadmeShowcase
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Now;
    private static readonly IBrush Green = new SolidColorBrush(Color.Parse("#34C759"));
    private static readonly IBrush Red = new SolidColorBrush(Color.Parse("#FF3B30"));
    private static readonly IBrush Orange = new SolidColorBrush(Color.Parse("#FF9F0A"));
    private static readonly IBrush Gray = new SolidColorBrush(Color.Parse("#8E8E93"));

    [AvaloniaFact]
    public async Task RenderReadmeImages()
    {
        var output = Environment.GetEnvironmentVariable("SERVERDESK_README_OUT");
        Assert.SkipWhen(string.IsNullOrEmpty(output), "Only for build/readme/make-readme-images.sh.");
        Environment.SetEnvironmentVariable("SERVERDESK_SNAPSHOTS", output);
        // An empty kubeconfig: the Kubernetes tab must not list this machine's contexts.
        var kubeconfig = Path.Combine(Path.GetTempPath(), "serverdesk-readme-kubeconfig-" + Guid.NewGuid().ToString("N"));
        await File.WriteAllTextAsync(kubeconfig, "apiVersion: v1\nkind: Config\nclusters: []\ncontexts: []\nusers: []\n");
        Environment.SetEnvironmentVariable("KUBECONFIG", kubeconfig);

        await using var app = await ShellHarness.StartAsync(sampleServers: 250);
        try
        {
            await SeedHealthAsync(app);
            foreach (var (theme, suffix) in new[] { (ThemeVariant.Light, "light"), (ThemeVariant.Dark, "dark") })
            {
                Application.Current!.RequestedThemeVariant = theme;
                await RenderAsync(app, suffix);
            }
        }
        finally
        {
            Application.Current!.RequestedThemeVariant = ThemeVariant.Light;
            Environment.SetEnvironmentVariable("KUBECONFIG", null);
            Environment.SetEnvironmentVariable("SERVERDESK_SNAPSHOTS", null);
            File.Delete(kubeconfig);
        }
    }

    private static async Task SeedHealthAsync(ShellHarness app)
    {
        var random = new Random(7);
        var servers = app.Store.Snapshot.Servers;
        var samples = new List<HealthSample>();
        for (var i = 0; i < servers.Count; i++)
        {
            var at = Now.AddMinutes(-random.Next(1, 4));
            if (i % 97 == 17)
            {
                samples.Add(HealthSample.Reachability(servers[i].Id, at, false, "yanıt vermiyor"));
                continue;
            }
            var reading = new HealthReading(random.Next(2, 55), random.Next(25, 80), random.Next(18, 75), "/", random.NextDouble() * 2,
                TimeSpan.FromDays(random.Next(1, 90)));
            if (i % 83 == 9) reading = reading with { Disk = 93, DiskMount = "/var" };
            if (i % 89 == 21) reading = reading with { Cpu = 91 };
            samples.Add(HealthSample.From(servers[i].Id, at, reading));
        }
        await new SqliteHealthRepository(app.Database).AddAsync(samples, TestContext.Current.CancellationToken);
        await app.Health.LoadAsync();
    }

    private static async Task RenderAsync(ShellHarness app, string suffix)
    {
        app.Shell.Query = "";
        app.Shell.Go(Page.Servers);
        var servers = app.Shell.Servers;
        servers.SelectedRow = servers.Rows.First(r => r.Name.StartsWith("PRD-APP", StringComparison.Ordinal));
        app.Snapshot($"servers-{suffix}");

        app.Shell.Go(Page.Dashboard);
        app.Snapshot($"dashboard-{suffix}");

        await CriticalConfirmAsync(app, suffix);
        RenderDocker(app, suffix);
        RenderKubernetes(app, suffix);
    }

    private static async Task CriticalConfirmAsync(ShellHarness app, string suffix)
    {
        await app.Commands.ReloadAsync();
        app.Shell.Go(Page.Commands);
        var server = app.Store.Snapshot.Servers.First(s => s.Name.StartsWith("PRD-DB", StringComparison.Ordinal) && s.Endpoints.Any(e => e.Protocol == Core.Inventory.EndpointProtocol.Ssh));
        var run = app.Shell.Commands.OpenRun("Komut çalıştır", "sudo systemctl restart postgresql", server.Id);
        var running = run.RunCommand.ExecuteAsync(null);
        var confirm = Assert.IsType<CriticalConfirmViewModel>(app.Shell.ActiveSheet);
        confirm.Typed = server.Name[..6];
        app.Snapshot($"critical-{suffix}");
        app.Shell.DismissCommand.Execute(null); // cancels the confirmation: nothing runs
        await running;
        app.Shell.DismissCommand.Execute(null);
    }

    private static void RenderDocker(ShellHarness app, string suffix)
    {
        app.Shell.Go(Page.Containers);
        app.Shell.Containers.Mode = app.Shell.Containers.Modes[1];
        var docker = app.Shell.Containers.Docker;
        ShellHarness.Render();
        Put(docker, nameof(DockerViewModel.SelectedTarget), docker.Targets.First(t => t.Server.Name.StartsWith("PRD-APP", StringComparison.Ordinal)));
        docker.Containers.Clear();
        DockerContainer[] containers =
        [
            new("3f9a1c2b7d4e", "edge-proxy", "traefik:v3.5", "running", "Up 12 days (healthy)", "0.0.0.0:80->80/tcp, 0.0.0.0:443->443/tcp", "12 days ago"),
            new("8b21e9d0c5a7", "storefront-web", "ghcr.io/acme/storefront:4.8.2", "running", "Up 3 days (healthy)", "127.0.0.1:8080->8080/tcp", "3 days ago"),
            new("c47d5e1f9a20", "storefront-api", "ghcr.io/acme/storefront-api:4.8.2", "running", "Up 3 days (healthy)", "127.0.0.1:8081->8080/tcp", "3 days ago"),
            new("1e6b8a3c2f95", "order-worker", "ghcr.io/acme/order-worker:4.8.2", "restarting", "Restarting (1) 8 seconds ago", "", "3 days ago"),
            new("5a0f7c9e3b18", "postgres", "postgres:17.6", "running", "Up 12 days (healthy)", "127.0.0.1:5432->5432/tcp", "12 days ago"),
            new("9d3e2b6a1c47", "redis", "redis:7.4-alpine", "running", "Up 12 days", "127.0.0.1:6379->6379/tcp", "12 days ago"),
            new("e2c8f1a5d936", "rabbitmq", "rabbitmq:4.1-management", "running", "Up 12 days (healthy)", "127.0.0.1:15672->15672/tcp", "12 days ago"),
            new("7b4a9d0e6c21", "prometheus", "prom/prometheus:v3.6.0", "running", "Up 9 days", "127.0.0.1:9090->9090/tcp", "9 days ago"),
            new("2c5f8e1b7a39", "grafana", "grafana/grafana:12.2.0", "running", "Up 9 days", "127.0.0.1:3000->3000/tcp", "9 days ago"),
            new("6f1d3a8c9e52", "backup-nightly", "ghcr.io/acme/pg-backup:1.3", "exited", "Exited (0) 6 hours ago", "", "6 hours ago"),
        ];
        foreach (var c in containers)
            docker.Containers.Add(new DockerRow(c, c.State switch { "running" => Green, "restarting" => Orange, "exited" => Gray, _ => Red }));
        docker.SelectedContainer = docker.Containers[1];
        Put(docker, nameof(DockerViewModel.IsConnected), true);
        Put(docker, nameof(DockerViewModel.StatusText), "Docker 29.0.1 · deploy@10.3.195.10");
        Put(docker, nameof(DockerViewModel.Logs), string.Join('\n', Enumerable.Range(0, 18).Select(i =>
            $"{Now.AddSeconds(i * 3 - 60):yyyy-MM-ddTHH:mm:ss}Z  INFO  GET /{(i % 3 == 0 ? "api/products" : i % 3 == 1 ? "cart" : "health")} 200 {12 + i * 7 % 40}ms")));
        app.Snapshot($"docker-{suffix}");
    }

    private static void RenderKubernetes(ShellHarness app, string suffix)
    {
        app.Shell.Containers.Mode = app.Shell.Containers.Modes[0];
        var kube = app.Shell.Containers.Kubernetes;
        ShellHarness.Render();
        var context = new KubeContextItem(new KubeContext("prod-eu-west", "prod-eu-west", "shop"));
        kube.Contexts.Clear();
        kube.Contexts.Add(context);
        Put(kube, nameof(KubernetesViewModel.SelectedContext), context);
        Put(kube, nameof(KubernetesViewModel.Environment), kube.Environments.Single(e => e.Value == Core.Inventory.ServerEnvironment.Production));
        kube.Namespaces.Clear();
        foreach (var ns in new[] { "default", "monitoring", "shop" }) kube.Namespaces.Add(ns);
        Put(kube, nameof(KubernetesViewModel.SelectedNamespace), "shop");
        kube.Pods.Clear();
        KubePod[] pods =
        [
            new("storefront-api-6c9f7d8b54-2xkqp", "shop", "Running", "1/1", 0, Now.AddDays(-3), "node-eu-west-1a", ["api"]),
            new("storefront-api-6c9f7d8b54-h7m4z", "shop", "Running", "1/1", 0, Now.AddDays(-3), "node-eu-west-1b", ["api"]),
            new("storefront-api-6c9f7d8b54-tq9wd", "shop", "Running", "1/1", 0, Now.AddDays(-3), "node-eu-west-1c", ["api"]),
            new("storefront-web-58d4b9c7f6-k2v8n", "shop", "Running", "2/2", 0, Now.AddDays(-3), "node-eu-west-1a", ["web", "metrics"]),
            new("storefront-web-58d4b9c7f6-r5x1p", "shop", "Running", "2/2", 1, Now.AddDays(-3), "node-eu-west-1b", ["web", "metrics"]),
            new("order-worker-7f5c6d9b8-zl3jw", "shop", "CrashLoopBackOff", "0/1", 7, Now.AddMinutes(-26), "node-eu-west-1c", ["worker"]),
            new("order-worker-7f5c6d9b8-9fh2c", "shop", "Running", "1/1", 0, Now.AddHours(-5), "node-eu-west-1a", ["worker"]),
            new("redis-0", "shop", "Running", "1/1", 0, Now.AddDays(-21), "node-eu-west-1b", ["redis"]),
            new("search-indexer-5b7c8d6f4-wq7tr", "shop", "Pending", "0/1", 0, Now.AddMinutes(-1), "—", ["indexer"]),
        ];
        foreach (var p in pods)
            kube.Pods.Add(new KubePodRow(p, p.IsFailing ? Red : p.IsRunning ? Green : p.Status == "Pending" ? Orange : Gray));
        kube.SelectedPod = kube.Pods[0];
        Put(kube, nameof(KubernetesViewModel.Deployment), "storefront-api");
        Put(kube, nameof(KubernetesViewModel.IsConnected), true);
        Put(kube, nameof(KubernetesViewModel.StatusText), "Kubernetes v1.34.1 · prod-eu-west");
        Put(kube, nameof(KubernetesViewModel.Logs), string.Join('\n', Enumerable.Range(0, 18).Select(i =>
            $"{{\"ts\":\"{Now.AddSeconds(i * 2 - 40):HH:mm:ss}\",\"level\":\"info\",\"route\":\"/api/{(i % 2 == 0 ? "orders" : "products")}\",\"status\":200,\"ms\":{8 + i * 5 % 30}}}")));
        app.Snapshot($"kubernetes-{suffix}");
    }

    /// <summary>Sets a generated observable property without its change hooks, so nothing tries to connect.</summary>
    private static void Put(object model, string property, object? value)
    {
        var field = model.GetType().GetField($"<{property}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"No backing field for {property}.");
        field.SetValue(model, value);
        var notify = typeof(CommunityToolkit.Mvvm.ComponentModel.ObservableObject).GetMethod("OnPropertyChanged",
            BindingFlags.Instance | BindingFlags.NonPublic, [typeof(string)])!;
        notify.Invoke(model, [string.Empty]); // every property, including the computed ones
    }
}
