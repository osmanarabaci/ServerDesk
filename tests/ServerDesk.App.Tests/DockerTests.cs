using System.Diagnostics;
using System.Net.Sockets;
using Avalonia.Headless.XUnit;
using ServerDesk.App.ViewModels;
using ServerDesk.Core.Commands;
using ServerDesk.Core.Inventory;
using ServerDesk.Core.Vault;

namespace ServerDesk.App.Tests;

/// <summary>Docker tab against tests/docker/docker-ssh (docker through passwordless sudo); skipped when missing.</summary>
public sealed class DockerTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Now;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string? KeyPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var key = Path.Combine(dir.FullName, "tests", "docker", "docker-ssh", ".keys", "id_ed25519");
            if (File.Exists(key)) return key;
        }
        return null;
    }

    private static async Task LocalDockerAsync(params string[] args)
    {
        var start = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        await process.WaitForExitAsync(Token);
    }

    private static async Task WaitAsync(ShellHarness app, Func<bool> done)
    {
        for (var i = 0; i < 300 && !done(); i++)
        {
            if (app.Shell.Prompt is HostKeyPromptViewModel hostKey) hostKey.TrustCommand.Execute(null);
            ShellHarness.Render();
            await Task.Delay(30, Token);
        }
        ShellHarness.Render();
        Assert.True(done(), "Timed out");
    }

    private static async Task<(ShellHarness App, DockerViewModel Docker, string Container)> StartAsync(ServerEnvironment environment)
    {
        var keyPath = KeyPath();
        Assert.SkipWhen(keyPath is null, "tests/docker/docker-ssh/.keys not found.");
        try
        {
            using var probe = new TcpClient();
            await probe.ConnectAsync("127.0.0.1", 2223, Token);
        }
        catch (SocketException)
        {
            Assert.Skip("Docker SSH test target is not running on 127.0.0.1:2223.");
        }

        var name = "sd-ui-test-" + Guid.NewGuid().ToString("N")[..8];
        await LocalDockerAsync("run", "-d", "--name", name, "-e", "TOKEN=gizli", "alpine:3.22", "sh", "-c", "while true; do echo merhaba; sleep 1; done");

        var app = await ShellHarness.StartAsync();
        try
        {
            return (app, await ConnectAsync(app, keyPath!, name, environment), name);
        }
        catch
        {
            await app.DisposeAsync();
            await LocalDockerAsync("rm", "-f", name); // the test never got to its own cleanup
            throw;
        }
    }

    private static async Task<DockerViewModel> ConnectAsync(ShellHarness app, string keyPath, string name, ServerEnvironment environment)
    {
        await app.Commands.ReloadAsync();
        var credential = new VaultCredential(Guid.NewGuid(), CredentialKind.SshKey, "docker-test", "dev", null, File.ReadAllText(keyPath), null, Now, Now);
        await app.Vault.SaveCredentialAsync(credential);
        var server = new Server(Guid.NewGuid(), "DOCKER-01", "127.0.0.1", environment, ServerOs.Linux, null, false, null, [],
            [new ServerEndpoint(Guid.NewGuid(), EndpointProtocol.Ssh, 2223, credential.Id, null)], Now, Now);
        await app.Store.SaveServerAsync(server);

        app.Shell.Go(Page.Containers);
        var docker = app.Shell.Containers.Docker;
        Assert.True(app.Shell.Containers.IsDocker);
        docker.SelectedTarget = docker.Targets.Single(t => t.Server.Id == server.Id);
        await WaitAsync(app, () => docker.Containers.Any(c => c.Name == name)); // the list loads right after connecting
        docker.SelectedContainer = docker.Containers.Single(c => c.Name == name);
        return docker;
    }

    [AvaloniaFact]
    public async Task ListsContainers_ShowsLogsAndDetails_StopNeedsConfirmation()
    {
        var (app, docker, name) = await StartAsync(ServerEnvironment.Development);
        try
        {
            Assert.Contains("sudo ile", docker.StatusText, StringComparison.Ordinal);
            await WaitAsync(app, () => docker.Logs.Contains("merhaba", StringComparison.Ordinal));
            app.Snapshot("90-docker");

            docker.Tab = docker.Tabs[1];
            await WaitAsync(app, () => docker.Details.Any(d => d.Key == "Ortam değişkenleri"));
            Assert.DoesNotContain(docker.Details, d => d.Value.Contains("gizli", StringComparison.Ordinal));

            var stopping = docker.StopCommand.ExecuteAsync(null);
            var confirm = Assert.IsType<CriticalConfirmViewModel>(app.Shell.Prompt);
            Assert.False(confirm.RequireTyping);
            confirm.ConfirmCommand.Execute(null);
            await stopping;
            await WaitAsync(app, () => docker.Containers.Single(c => c.Name == name).Container.State == "exited");

            var entry = app.Commands.Library.History[0];
            Assert.Equal(($"sudo -n docker stop {name}", 0), (entry.Command, entry.ExitCode!.Value));

            // Starting needs no confirmation.
            docker.SelectedContainer = docker.Containers.Single(c => c.Name == name);
            await docker.StartCommand.ExecuteAsync(null);
            Assert.Null(app.Shell.Prompt);
            await WaitAsync(app, () => docker.Containers.Single(c => c.Name == name).Container.State == "running");
        }
        finally
        {
            await app.DisposeAsync();
            await LocalDockerAsync("rm", "-f", name);
        }
    }

    [AvaloniaFact]
    public async Task PermissionDenied_OffersTerminalFix()
    {
        var keyPath = KeyPath();
        Assert.SkipWhen(keyPath is null, "tests/docker/docker-ssh/.keys not found.");
        try
        {
            using var probe = new TcpClient();
            await probe.ConnectAsync("127.0.0.1", 2223, Token);
        }
        catch (SocketException)
        {
            Assert.Skip("Docker SSH test target is not running on 127.0.0.1:2223.");
        }

        await using var app = await ShellHarness.StartAsync();
        var credential = new VaultCredential(Guid.NewGuid(), CredentialKind.SshKey, "nodocker", "nodocker", null, File.ReadAllText(keyPath!), null, Now, Now);
        await app.Vault.SaveCredentialAsync(credential);
        var server = new Server(Guid.NewGuid(), "DOCKER-02", "127.0.0.1", ServerEnvironment.Staging, ServerOs.Linux, null, false, null, [],
            [new ServerEndpoint(Guid.NewGuid(), EndpointProtocol.Ssh, 2223, credential.Id, null)], Now, Now);
        await app.Store.SaveServerAsync(server);
        app.Shell.Go(Page.Containers);
        var docker = app.Shell.Containers.Docker;

        docker.SelectedTarget = docker.Targets.Single(t => t.Server.Id == server.Id);
        await WaitAsync(app, () => docker.CanFixPermission);
        Assert.False(docker.IsConnected);
        app.Snapshot("92-docker-permission");

        // Cancelling opens nothing.
        var fixing = docker.FixPermissionCommand.ExecuteAsync(null);
        Assert.IsType<CriticalConfirmViewModel>(app.Shell.Prompt);
        app.Shell.DismissCommand.Execute(null);
        await fixing;
        Assert.False(app.Shell.Terminal.HasSessions);

        fixing = docker.FixPermissionCommand.ExecuteAsync(null);
        var confirm = Assert.IsType<CriticalConfirmViewModel>(app.Shell.Prompt);
        Assert.Contains("usermod -aG docker", confirm.Command, StringComparison.Ordinal);
        Assert.False(confirm.RequireTyping);
        confirm.ConfirmCommand.Execute(null);
        await fixing;

        var session = Assert.IsType<TerminalSessionViewModel>(app.Shell.Terminal.Active);
        Assert.Equal(Page.Terminal, app.Shell.CurrentPage);
        Assert.Equal("docker izni · DOCKER-02", session.Title);
        Assert.Equal(Infrastructure.Containers.DockerHost.GrantAccessCommand, session.InitialCommand);
    }

    [AvaloniaFact]
    public async Task Production_RestartAndRemoveNeedServerName_TerminalOpensExecTab()
    {
        var (app, docker, name) = await StartAsync(ServerEnvironment.Production);
        try
        {
            Assert.True(docker.IsProduction);
            var restarting = docker.RestartCommand.ExecuteAsync(null);
            var confirm = Assert.IsType<CriticalConfirmViewModel>(app.Shell.Prompt);
            Assert.True(confirm.RequireTyping);
            app.Snapshot("91-docker-production");
            app.Shell.DismissCommand.Execute(null);
            await restarting;
            Assert.Empty(app.Commands.Library.History); // cancelled: nothing ran

            await docker.OpenTerminalCommand.ExecuteAsync(null);
            Assert.Equal(Page.Terminal, app.Shell.CurrentPage);
            var session = Assert.IsType<TerminalSessionViewModel>(app.Shell.Terminal.Active);
            Assert.Equal($"{name} · DOCKER-01", session.Title);
            Assert.StartsWith($"sudo -n docker exec -it {name} ", session.InitialCommand, StringComparison.Ordinal);
            Assert.True(session.IsProduction);
        }
        finally
        {
            await app.DisposeAsync();
            await LocalDockerAsync("rm", "-f", name);
        }
    }
}
