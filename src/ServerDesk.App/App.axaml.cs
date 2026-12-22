using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ServerDesk.App.Services;
using ServerDesk.App.ViewModels;
using ServerDesk.App.Views;
using ServerDesk.Core;
using ServerDesk.Core.Commands;
using ServerDesk.Core.Health;
using ServerDesk.Core.Inventory;
using ServerDesk.Core.Settings;
using ServerDesk.Infrastructure;
using ServerDesk.Infrastructure.Inventory;
using ServerDesk.Infrastructure.Rdp;

namespace ServerDesk.App;

public sealed partial class App : Application
{
    private AppPaths? _paths;
    private ILogger? _logger;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        // Only the real desktop app touches user data; headless UI tests build their own services.
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            try
            {
                Start(desktop);
            }
            catch (Exception ex)
            {
                // A window with the reason instead of a silent exit (unwritable folder, damaged or newer database).
                if (_logger is { } logger) Log.StartFailed(logger, ex);
                desktop.MainWindow = new StartupMessageWindow("ServerDesk başlatılamadı",
                    $"{ex.Message}\n\nVeri ve günlük klasörü:\n{_paths?.Root ?? "bulunamadı"}");
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void Start(IClassicDesktopStyleApplicationLifetime desktop)
    {
        _paths = ServiceCollectionExtensions.ResolvePlatformPaths();
        var instance = InstanceLock.TryAcquire(_paths, TimeSpan.FromSeconds(3));
        if (instance is null)
        {
            desktop.MainWindow = new StartupMessageWindow("ServerDesk zaten açık",
                "Kasanın ve envanterin korunması için aynı anda tek ServerDesk çalışır. Açık olan pencereyi kullanın.");
            return;
        }

        var services = BuildServices(_paths);
        var logger = _logger = services.GetRequiredService<ILogger<App>>();
        Log.Starting(logger, RuntimeInformation.OSDescription, RuntimeInformation.OSArchitecture);
        desktop.Exit += (_, _) =>
        {
            Log.Exiting(logger);
            services.Dispose();
            instance.Dispose();
        };

        // Schema first: the inventory loads right after the window opens.
        services.GetRequiredService<SqliteDatabase>().MigrateAsync().GetAwaiter().GetResult();
        FreeRdpSession.DeleteLeftoverDownloads();

        var shell = services.GetRequiredService<ShellViewModel>();
        WatchUnhandledErrors(logger, shell);
        desktop.MainWindow = new MainWindow { DataContext = shell };
        desktop.MainWindow.Opened += async (_, _) => await shell.InitializeAsync();
    }

    /// <summary>
    /// An error nobody caught ends one action, not the app with every open session: it is logged and
    /// shown. Errors on other threads still end the process, but leave a log entry.
    /// </summary>
    private static void WatchUnhandledErrors(ILogger logger, ShellViewModel shell)
    {
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            Log.Unhandled(logger, e.Exception);
            e.Handled = true;
            shell.ShowToast($"Beklenmeyen hata: {e.Exception.Message}");
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Unobserved(logger, e.Exception);
            e.SetObserved();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Crashed(logger, e.ExceptionObject as Exception);
    }

    private static ServiceProvider BuildServices(AppPaths paths)
    {
        var services = new ServiceCollection();
        services.AddServerDeskInfrastructure(paths);
        services.AddSingleton(_ => new SqliteDatabase(paths.Database));
        services.AddSingleton<IInventoryRepository, SqliteInventoryRepository>();
        services.AddSingleton<InventoryStore>();
        services.AddSingleton<ICommandRepository, SqliteCommandRepository>();
        services.AddSingleton<CommandStore>();
        services.AddSingleton<IHealthRepository, SqliteHealthRepository>();
        services.AddSingleton<HealthMonitor>();
        services.AddSingleton<UpdateService>();
        services.AddSingleton<IKubeContextRepository, SqliteKubeContextRepository>();
        services.AddSingleton<IRecentConnectionRepository, SqliteRecentConnectionRepository>();
        services.AddSingleton<RecentConnectionsService>();
        services.AddSingleton<ISettingsRepository, SqliteSettingsRepository>();
        services.AddSingleton<SettingsService>();
        services.AddSingleton<VaultService>();
        services.AddSingleton(sp => new ClipboardService(() =>
            (Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow?.Clipboard));
        services.AddSingleton<ShellViewModel>();
        return services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true,
        });
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Information, Message = "ServerDesk starting on {OS} ({Arch})")]
        public static partial void Starting(ILogger logger, string os, Architecture arch);

        [LoggerMessage(Level = LogLevel.Information, Message = "ServerDesk exiting")]
        public static partial void Exiting(ILogger logger);

        [LoggerMessage(Level = LogLevel.Critical, Message = "ServerDesk could not start")]
        public static partial void StartFailed(ILogger logger, Exception exception);

        [LoggerMessage(Level = LogLevel.Error, Message = "Unhandled error on the UI thread")]
        public static partial void Unhandled(ILogger logger, Exception exception);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Error in a background task")]
        public static partial void Unobserved(ILogger logger, Exception exception);

        [LoggerMessage(Level = LogLevel.Critical, Message = "Unhandled error; the process ends")]
        public static partial void Crashed(ILogger logger, Exception? exception);
    }
}
