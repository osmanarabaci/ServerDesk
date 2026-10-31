using System.Net.Sockets;
using Avalonia.Headless.XUnit;
using ServerDesk.App.ViewModels;
using ServerDesk.Core.Commands;
using ServerDesk.Core.Inventory;
using ServerDesk.Core.Vault;
using ServerDesk.Infrastructure.Ssh;

namespace ServerDesk.App.Tests;

/// <summary>Komut Merkezi: run sheet, Production confirmation, rules, and the terminal Enter guard.</summary>
public sealed class CommandCenterTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Now;

    private static async Task<Server> AddServerAsync(ShellHarness app, string name, ServerEnvironment environment,
        string host = "10.0.0.9", int port = 22, Guid? credentialId = null)
    {
        var server = new Server(Guid.NewGuid(), name, host, environment, ServerOs.Linux, null, false, null, [],
            [new ServerEndpoint(Guid.NewGuid(), EndpointProtocol.Ssh, port, credentialId, null)], Now, Now);
        await app.Store.SaveServerAsync(server);
        return server;
    }

    private static async Task<ShellHarness> StartAsync()
    {
        var app = await ShellHarness.StartAsync();
        await app.Commands.ReloadAsync();
        return app;
    }

    [AvaloniaFact]
    public async Task Template_AsksVariablesAndQuotesThemInPreview()
    {
        await using var app = await StartAsync();
        var server = await AddServerAsync(app, "STG-APP-01", ServerEnvironment.Staging);
        app.Shell.Go(Page.Commands);
        app.Shell.Commands.Tab = app.Shell.Commands.Tabs[2];
        var template = app.Shell.Commands.Templates.Single(t => t.Name == "Servis logları");

        app.Shell.Commands.RunSavedCommand.Execute(template);
        var run = Assert.IsType<CommandRunViewModel>(app.Shell.ActiveSheet);
        Assert.Equal(["servis", "satir"], run.Variables.Select(v => v.Name));
        Assert.Equal("Değişkenleri doldurun", run.Preview);

        run.Variables[0].Value = "nginx; reboot";
        run.Variables[1].Value = "200";
        run.Target = run.Targets.Single(t => t.Server.Id == server.Id);
        Assert.Equal("journalctl -u 'nginx; reboot' -n 200 --no-pager", run.Preview);
        Assert.False(run.IsCritical); // the value is quoted, and the target is not Production
        app.Snapshot("50-command-run");

        app.Shell.DismissCommand.Execute(null);
        Assert.Null(app.Shell.ActiveSheet);
    }

    [AvaloniaFact]
    public async Task ProductionCriticalCommand_NeedsServerNameAndCancelRunsNothing()
    {
        await using var app = await StartAsync();
        var server = await AddServerAsync(app, "PRD-DB-01", ServerEnvironment.Production);
        var run = app.Shell.Commands.OpenRun("Komut çalıştır", "sudo systemctl restart postgresql", server.Id);
        Assert.True(run.IsProductionTarget);
        Assert.True(run.IsCritical);

        var running = run.RunCommand.ExecuteAsync(null);
        var confirm = Assert.IsType<CriticalConfirmViewModel>(app.Shell.ActiveSheet);
        Assert.Contains("Servis", confirm.Rule, StringComparison.Ordinal);
        app.Snapshot("51-critical-confirm");

        confirm.Typed = "prd-db-01";
        Assert.False(confirm.CanConfirm);
        confirm.ConfirmCommand.Execute(null);
        Assert.False(confirm.Result.IsCompleted);

        app.Shell.DismissCommand.Execute(null); // Esc cancels the confirmation only
        await running;
        Assert.Same(run, app.Shell.ActiveSheet);
        Assert.Equal("Onay verilmedi; komut çalıştırılmadı.", run.Error);
        Assert.Equal(RunState.Idle, run.State);
        Assert.Empty(app.Commands.Library.History);
    }

    [AvaloniaFact]
    public async Task Rules_AddValidatesAndRejectsDuplicates()
    {
        await using var app = await StartAsync();
        var commands = app.Shell.Commands;

        commands.NewPattern = " * ";
        await commands.AddPatternCommand.ExecuteAsync(null);
        Assert.True(commands.HasPatternError);

        commands.NewPattern = "helm uninstall";
        await commands.AddPatternCommand.ExecuteAsync(null);
        Assert.Equal("helm uninstall", Assert.Single(commands.UserPatterns).Pattern);
        Assert.NotNull(app.Commands.Check("cd x && HELM uninstall api"));

        commands.NewPattern = "HELM UNINSTALL";
        await commands.AddPatternCommand.ExecuteAsync(null);
        Assert.Contains("zaten var", commands.PatternError, StringComparison.Ordinal);
        commands.Tab = commands.Tabs[3];
        app.Shell.Go(Page.Commands);
        app.Snapshot("52-command-rules");

        await commands.DeletePatternCommand.ExecuteAsync(commands.UserPatterns[0]);
        Assert.Empty(commands.UserPatterns);
    }

    private static TerminalSessionViewModel Terminal(Server server) =>
        new(server.Name, server.Environment, true, new SshTarget(server.Host, 22, "ops"), new SshAuth("x", null, null),
            _ => Task.FromResult(true), _ => { })
        {
            ServerId = server.Id,
        };

    [AvaloniaFact]
    public async Task TerminalEnter_RecordsHistoryAndGuardsProduction()
    {
        await using var app = await StartAsync();
        var production = Terminal(await AddServerAsync(app, "PRD-WEB-01", ServerEnvironment.Production));
        var development = Terminal(await AddServerAsync(app, "DEV-WEB-01", ServerEnvironment.Development));

        Assert.True(await app.Shell.GuardTerminalInputAsync(production, "df -h", false));
        Assert.True(await app.Shell.GuardTerminalInputAsync(production, " export TOKEN=secret", false));
        Assert.True(await app.Shell.GuardTerminalInputAsync(development, "rm -rf build", false));
        Assert.Null(app.Shell.Prompt);

        var guarded = app.Shell.GuardTerminalInputAsync(production, "reboot", false);
        var confirm = Assert.IsType<CriticalConfirmViewModel>(app.Shell.Prompt);
        Assert.True(confirm.IsInteractive);
        confirm.Cancel();
        Assert.False(await guarded);

        var pasted = app.Shell.GuardTerminalInputAsync(production, "ls\rkubectl delete ns payments\r", true);
        confirm = Assert.IsType<CriticalConfirmViewModel>(app.Shell.Prompt);
        confirm.Typed = "PRD-WEB-01";
        confirm.ConfirmCommand.Execute(null);
        Assert.True(await pasted);

        await Task.Delay(50, TestContext.Current.CancellationToken); // history is written in the background
        ShellHarness.Render();
        var history = app.Commands.Library.History;
        Assert.Equal(["rm -rf build", "df -h"], history.Select(h => h.Command));
        Assert.All(history, h => Assert.Equal(CommandSource.Interactive, h.Source));
        Assert.All(history, h => Assert.Null(h.ExitCode));
        Assert.Equal("Etkileşimli", app.Shell.Commands.History[1].SourceText);
    }

    [AvaloniaFact]
    public async Task History_StarTogglesFavorite()
    {
        await using var app = await StartAsync();
        var server = await AddServerAsync(app, "DEV-01", ServerEnvironment.Development);
        await app.Commands.AddHistoryAsync(new CommandHistoryEntry(0, server.Id, server.Name, "docker ps", CommandSource.CommandCenter, 0, false, Now));

        await app.Shell.Commands.ToggleFavoriteCommand.ExecuteAsync(app.Shell.Commands.History[0]);
        Assert.Equal("docker ps", Assert.Single(app.Shell.Commands.Favorites).Text);
        Assert.True(app.Shell.Commands.History[0].IsFavorite);

        await app.Shell.Commands.ToggleFavoriteCommand.ExecuteAsync(app.Shell.Commands.History[0]);
        Assert.Empty(app.Shell.Commands.Favorites);
    }

    private static string? SpikeKey()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var key = Path.Combine(dir.FullName, "spikes", "TerminalSpike", "docker", ".keys", "id_ed25519");
            if (File.Exists(key)) return key;
        }
        return null;
    }

    /// <summary>End to end against the spike's OpenSSH container; skipped when it is not running.</summary>
    [AvaloniaFact]
    public async Task Run_AgainstTestContainer_StreamsOutputAndRecordsExitCode()
    {
        var keyPath = SpikeKey();
        Assert.SkipWhen(keyPath is null, "Spike SSH key not found.");
        try
        {
            using var probe = new TcpClient();
            await probe.ConnectAsync("127.0.0.1", 2222, TestContext.Current.CancellationToken);
        }
        catch (SocketException)
        {
            Assert.Skip("SSH test container is not running on 127.0.0.1:2222.");
        }

        await using var app = await StartAsync();
        var credential = new VaultCredential(Guid.NewGuid(), CredentialKind.SshKey, "spike", "dev", null, File.ReadAllText(keyPath!), null, Now, Now);
        await app.Vault.SaveCredentialAsync(credential);
        var server = await AddServerAsync(app, "DEV-SPIKE", ServerEnvironment.Development, "127.0.0.1", 2222, credential.Id);

        var run = app.Shell.Commands.OpenRun("Komut çalıştır", "echo merhaba-ğüş; echo hata >&2; exit 4", server.Id);
        var running = run.RunCommand.ExecuteAsync(null);
        for (var i = 0; i < 200 && !running.IsCompleted; i++)
        {
            if (app.Shell.Prompt is HostKeyPromptViewModel hostKey) hostKey.TrustCommand.Execute(null);
            ShellHarness.Render();
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
        await running;
        ShellHarness.Render();

        Assert.Equal(RunState.Done, run.State);
        Assert.Equal("Çıkış 4", run.ResultText);
        Assert.Contains("merhaba-ğüş", run.Output, StringComparison.Ordinal);
        Assert.Contains("hata", run.Output, StringComparison.Ordinal);
        app.Snapshot("53-command-output");

        var entry = Assert.Single(app.Commands.Library.History);
        Assert.Equal((4, CommandSource.CommandCenter, "DEV-SPIKE"), (entry.ExitCode!.Value, entry.Source, entry.ServerName));
    }
}
