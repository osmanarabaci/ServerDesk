using System.Reflection;
using Velopack;
using Velopack.Sources;

namespace ServerDesk.App.Services;

/// <summary>
/// Velopack updates from the GitHub Releases feed baked in at build time
/// (<c>-p:UpdateFeed=https://github.com/owner/repo</c>). Off in development builds, in builds
/// without a feed and when the app was not installed by Velopack. Nothing is installed without
/// the user's click.
/// </summary>
public sealed class UpdateService
{
    private readonly UpdateManager? _manager;

    public UpdateService()
        : this(Feed())
    {
    }

    internal UpdateService(string? feed)
    {
        if (string.IsNullOrWhiteSpace(feed)) return;
        try
        {
            var manager = new UpdateManager(new GithubSource(feed, accessToken: null, prerelease: false));
            if (manager.IsInstalled) _manager = manager;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or IOException or UriFormatException)
        {
            // Not an installed copy (e.g. run from the build folder): updates stay off.
        }
    }

    public bool IsEnabled => _manager is not null;

    public string? CurrentVersion => _manager?.CurrentVersion?.ToString();

    /// <summary>Why the last check gave no answer (offline, feed unreachable); null when it did.</summary>
    public string? LastCheckError { get; private set; }

    /// <summary>The newer release, or null when up to date, offline (<see cref="LastCheckError"/>) or disabled.</summary>
    public async Task<UpdateInfo?> CheckAsync()
    {
        LastCheckError = null;
        if (_manager is null) return null;
        try
        {
            return await _manager.CheckForUpdatesAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            LastCheckError = ex.Message; // offline, feed unreachable or not readable: the next check tries again
            return null;
        }
    }

    /// <summary>Downloads (delta when possible) and verifies the update.</summary>
    public Task DownloadAsync(UpdateInfo update, Action<int> progress) =>
        _manager?.DownloadUpdatesAsync(update, progress) ?? Task.CompletedTask;

    /// <summary>Quits, applies the downloaded update and starts the new version.</summary>
    public void ApplyAndRestart(UpdateInfo update) => _manager?.ApplyUpdatesAndRestart(update);

    private static string? Feed() =>
        typeof(UpdateService).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "ServerDeskUpdateFeed")?.Value;
}
