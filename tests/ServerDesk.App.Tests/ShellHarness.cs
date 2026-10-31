using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using ServerDesk.App.Services;
using ServerDesk.App.ViewModels;
using ServerDesk.App.Views;
using ServerDesk.Core;
using ServerDesk.Infrastructure.Inventory;

namespace ServerDesk.App.Tests;

/// <summary>The real shell over a temporary database and vault.</summary>
internal sealed class ShellHarness : IAsyncDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "serverdesk-ui-" + Guid.NewGuid().ToString("N"));

    private ShellHarness()
    {
        Directory.CreateDirectory(_root);
        var paths = new AppPaths(_root);
        Database = new SqliteDatabase(paths.Database);
        Store = new InventoryStore(new SqliteInventoryRepository(Database));
        Commands = new CommandStore(new SqliteCommandRepository(Database));
        Vault = new VaultService(paths);
        Health = new HealthMonitor(new SqliteHealthRepository(Database), Store, Vault) { AutoScan = false };
        Window = new MainWindow { Width = 1280, Height = 800 };
        Clipboard = new ClipboardService(() => Window.Clipboard);
        Recent = new RecentConnectionsService(new SqliteRecentConnectionRepository(Database));
        Settings = new SettingsService(new SqliteSettingsRepository(Database));
        // No auto-lock: the test machine's screen lock must not lock the vault mid-test (AutoLockTests drive it themselves).
        Shell = new ShellViewModel(Store, Vault, Clipboard, Commands, Health, new SqliteKubeContextRepository(Database), recent: Recent,
            settings: Settings, autoLock: false);
        Window.DataContext = Shell;
    }

    public SqliteDatabase Database { get; }

    public InventoryStore Store { get; }

    public CommandStore Commands { get; }

    public HealthMonitor Health { get; }

    public RecentConnectionsService Recent { get; }

    public SettingsService Settings { get; }

    public VaultService Vault { get; }

    public ShellViewModel Shell { get; }

    public ClipboardService Clipboard { get; }

    public MainWindow Window { get; }

    public static async Task<ShellHarness> StartAsync(int sampleServers = 0, bool unlock = true)
    {
        var harness = new ShellHarness();
        await harness.Database.MigrateAsync();
        harness.Window.Show();
        await harness.Shell.InitializeAsync();
        if (unlock) await harness.Vault.CreateAsync("test-parolası-1");
        if (sampleServers > 0) await harness.Store.SeedSampleAsync(sampleServers);
        Render();
        return harness;
    }

    public static void Render()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Saves a PNG when SERVERDESK_SNAPSHOTS points at a folder; returns whether a frame was captured.</summary>
    public bool Snapshot(string name)
    {
        Render();
        using var frame = Window.CaptureRenderedFrame();
        if (frame is null) return false;
        if (Environment.GetEnvironmentVariable("SERVERDESK_SNAPSHOTS") is { Length: > 0 } dir)
        {
            Directory.CreateDirectory(dir);
            frame.Save(Path.Combine(dir, name + ".png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
        }
        return true;
    }

    public ValueTask DisposeAsync()
    {
        Window.Close();
        Vault.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        return ValueTask.CompletedTask;
    }
}
