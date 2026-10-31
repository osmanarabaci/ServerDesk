namespace ServerDesk.Core.Files;

/// <summary>A breadcrumb: a label and the absolute remote path it opens.</summary>
public sealed record PathCrumb(string Label, string Path);

/// <summary>
/// POSIX paths on the server (SFTP always uses '/'). Paths are absolute; "." and ".." are never
/// produced here, so a listing cannot walk out of a folder by name.
/// </summary>
public static class RemotePath
{
    public const string Root = "/";

    /// <exception cref="ArgumentException"><paramref name="name"/> is not a single safe name.</exception>
    public static string Combine(string directory, string name)
    {
        ArgumentNullException.ThrowIfNull(directory);
        if (!FileNames.IsSafe(name)) throw new ArgumentException($"Geçersiz dosya adı: {name}", nameof(name));
        return directory.TrimEnd('/') + "/" + name;
    }

    /// <summary>Joins a relative path made of '/'-separated safe names.</summary>
    public static string CombineRelative(string directory, string relative)
    {
        ArgumentNullException.ThrowIfNull(relative);
        return relative.Split('/').Aggregate(directory, Combine);
    }

    public static string Parent(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var trimmed = path.TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        return slash <= 0 ? Root : trimmed[..slash];
    }

    public static string Name(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var trimmed = path.TrimEnd('/');
        return trimmed.Length == 0 ? Root : trimmed[(trimmed.LastIndexOf('/') + 1)..];
    }

    /// <summary>"/var/www" → "/", "var", "www".</summary>
    public static IReadOnlyList<PathCrumb> Crumbs(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var crumbs = new List<PathCrumb> { new("/", Root) };
        var current = "";
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current += "/" + part;
            crumbs.Add(new PathCrumb(part, current));
        }
        return crumbs;
    }
}

public static class FileNames
{
    /// <summary>
    /// Suffix of an unfinished transfer. Data is written under this name and renamed when complete,
    /// so a cancelled or failed transfer never leaves a half-written file under the real name.
    /// </summary>
    public const string PartialSuffix = ".serverdesk-part";

    /// <summary>
    /// A single name that cannot address another folder: not empty, not "." or "..", and without
    /// separators or NUL. Names a server returns are checked with this before use on this machine.
    /// </summary>
    public static bool IsSafe(string? name) =>
        !string.IsNullOrEmpty(name) && name is not ("." or "..") && name.IndexOfAny(['/', '\\', '\0']) < 0;

    /// <summary>
    /// Resolves '/'-separated <paramref name="relative"/> under <paramref name="root"/> and makes
    /// sure the result stays inside it.
    /// </summary>
    /// <exception cref="ArgumentException">A part is unsafe or the path leaves the root.</exception>
    public static string LocalPathInside(string root, string relative)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(relative);
        var parts = relative.Split('/');
        if (!parts.All(IsSafe)) throw new ArgumentException($"Geçersiz yol: {relative}", nameof(relative));
        var fullRoot = Path.GetFullPath(root);
        var full = Path.GetFullPath(Path.Combine([fullRoot, .. parts]));
        var prefix = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!full.StartsWith(prefix, comparison)) throw new ArgumentException($"Yol hedef klasörün dışına çıkıyor: {relative}", nameof(relative));
        return full;
    }

    /// <summary>"1,2 MB" style sizes (Turkish decimal comma).</summary>
    public static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        var culture = System.Globalization.CultureInfo.GetCultureInfo("tr-TR");
        return unit == 0 ? $"{bytes} B" : value.ToString(value < 10 ? "0.0" : "0", culture) + " " + units[unit];
    }
}

public enum TransferDirection
{
    Upload,
    Download,
}

/// <summary>
/// One item of a planned transfer, relative to the folder being copied into. Folders are listed
/// before their contents so they can be created first.
/// </summary>
public sealed record TransferEntry(string RelativePath, bool IsDirectory, long Size);

public enum ConflictChoice
{
    Overwrite,
    Skip,
}

/// <summary>How a finished transfer was checked.</summary>
public enum VerificationKind
{
    /// <summary>SHA-256 of both sides matched.</summary>
    Sha256,

    /// <summary>The server has no sha256sum/shasum; only the size was compared (and matched).</summary>
    SizeOnly,

    /// <summary>Size or hash differ.</summary>
    Mismatch,
}

public sealed record TransferVerification(VerificationKind Kind, string? Sha256, string Detail);
