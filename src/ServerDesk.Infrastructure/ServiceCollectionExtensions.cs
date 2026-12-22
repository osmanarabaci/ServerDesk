using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;
using ServerDesk.Core;

namespace ServerDesk.Infrastructure;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers platform paths and file logging. Log files roll daily under <see cref="AppPaths.Logs"/>.
    /// </summary>
    public static IServiceCollection AddServerDeskInfrastructure(this IServiceCollection services, AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);

        paths.CreateRoot();
        Directory.CreateDirectory(paths.Logs);

        var serilog = new LoggerConfiguration()
            .MinimumLevel.Information()
            .Enrich.FromLogContext()
            .WriteTo.File(
                Path.Combine(paths.Logs, "serverdesk-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14,
                fileSizeLimitBytes: 10 * 1024 * 1024,
                rollOnFileSizeLimit: true,
                formatProvider: System.Globalization.CultureInfo.InvariantCulture)
            .CreateLogger();

        services.AddSingleton(paths);
        services.AddLogging(builder => builder.AddSerilog(serilog, dispose: true));

        return services;
    }

    public static AppPaths ResolvePlatformPaths() =>
        AppPaths.Resolve(
            Environment.GetEnvironmentVariable,
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
}
