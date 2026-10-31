using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ServerDesk.App.ViewModels;
using ServerDesk.App.Views;
using ServerDesk.Infrastructure;

namespace ServerDesk.App;

public sealed partial class App : Application
{
    private ServiceProvider? _services;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        _services = BuildServices();

        var logger = _services.GetRequiredService<ILogger<App>>();
        Log.Starting(logger, RuntimeInformation.OSDescription, RuntimeInformation.OSArchitecture);

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow
            {
                DataContext = _services.GetRequiredService<MainWindowViewModel>(),
            };
            desktop.Exit += (_, _) =>
            {
                Log.Exiting(logger);
                _services.Dispose();
            };
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static ServiceProvider BuildServices()
    {
        var services = new ServiceCollection();
        services.AddServerDeskInfrastructure(ServiceCollectionExtensions.ResolvePlatformPaths());
        services.AddSingleton<MainWindowViewModel>();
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
