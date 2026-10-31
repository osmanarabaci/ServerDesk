using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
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

namespace ServerDesk.App;

public sealed partial class App : Application
{
    private ServiceProvider? _services;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        // Only the real desktop app touches user data; headless UI tests build their own services.
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _services = BuildServices();
            var logger = _services.GetRequiredService<ILogger<App>>();
            Log.Starting(logger, RuntimeInformation.OSDescription, RuntimeInformation.OSArchitecture);

            // Schema first: the inventory loads right after the window opens.
            _services.GetRequiredService<SqliteDatabase>().MigrateAsync().GetAwaiter().GetResult();

            var shell = _services.GetRequiredService<ShellViewModel>();
            desktop.MainWindow = new MainWindow { DataContext = shell };
            desktop.MainWindow.Opened += async (_, _) => await shell.InitializeAsync();
            var services = _services;
            desktop.Exit += (_, _) =>
            {
                Log.Exiting(logger);
                services.Dispose();
            };
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static ServiceProvider BuildServices()
    {
        var services = new ServiceCollection();
        var paths = ServiceCollectionExtensions.ResolvePlatformPaths();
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
    }
}
