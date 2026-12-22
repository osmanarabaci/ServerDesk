using ServerDesk.Core;

namespace ServerDesk.App.Services;

/// <summary>
/// One ServerDesk per data folder: two would overwrite each other's vault saves. Holds
/// <c>instance.lock</c> open without sharing; the system releases it when the process ends, also
/// after a crash.
/// </summary>
public sealed class InstanceLock : IDisposable
{
    private readonly FileStream _file;

    private InstanceLock(FileStream file) => _file = file;

    /// <summary>The lock, or null when another instance still holds it after <paramref name="wait"/> (an update restart overlaps briefly).</summary>
    /// <exception cref="UnauthorizedAccessException">The data folder is not writable.</exception>
    public static InstanceLock? TryAcquire(AppPaths paths, TimeSpan wait)
    {
        ArgumentNullException.ThrowIfNull(paths);
        paths.CreateRoot();
        var path = Path.Combine(paths.Root, "instance.lock");
        var deadline = DateTime.UtcNow + wait;
        while (true)
        {
            try
            {
                return new InstanceLock(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(100);
            }
            catch (IOException)
            {
                return null;
            }
        }
    }

    public void Dispose() => _file.Dispose();
}
