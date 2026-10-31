using System.Globalization;
using System.Text.Json;

namespace ServerDesk.Core.Health;

public enum HealthStatus
{
    /// <summary>Never checked (older builds also stored port-only checks this way).</summary>
    Unknown = 0,

    /// <summary>Reachable: metrics below the thresholds, or only the port checked and open.</summary>
    Online = 1,

    /// <summary>Metrics read; at least one threshold is exceeded.</summary>
    Warning = 2,

    /// <summary>The port did not answer.</summary>
    Unreachable = 3,
}

/// <summary>What one check measured. Percentages are 0–100.</summary>
public sealed record HealthReading(double Cpu, double Memory, double Disk, string DiskMount, double? Load1, TimeSpan Uptime);

/// <summary>
/// One check of one server. Metrics are null when only reachability was checked; <see cref="Note"/>
/// says why (no profile, host key not trusted yet, SSH failed…).
/// </summary>
public sealed record HealthSample(
    Guid ServerId,
    DateTimeOffset At,
    HealthStatus Status,
    double? Cpu,
    double? Memory,
    double? Disk,
    string? DiskMount,
    double? Load1,
    TimeSpan? Uptime,
    string? Note)
{
    public bool HasMetrics => Cpu is not null;

    public static HealthSample From(Guid serverId, DateTimeOffset at, HealthReading reading) => new(
        serverId, at, HealthRules.Evaluate(reading), reading.Cpu, reading.Memory, reading.Disk, reading.DiskMount, reading.Load1, reading.Uptime, null);

    /// <summary>Port check only: online (with the reason metrics are missing) or unreachable.</summary>
    public static HealthSample Reachability(Guid serverId, DateTimeOffset at, bool reachable, string note) =>
        new(serverId, at, reachable ? HealthStatus.Online : HealthStatus.Unreachable, null, null, null, null, null, null, note);
}

/// <summary>Fixed thresholds (design: "Dikkat gerektirenler").</summary>
public static class HealthRules
{
    public const double CpuLimit = 85;
    public const double MemoryLimit = 90;
    public const double DiskLimit = 90;

    /// <summary>How long samples are kept.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromHours(24);

    public static HealthStatus Evaluate(HealthReading reading)
    {
        ArgumentNullException.ThrowIfNull(reading);
        return reading.Cpu >= CpuLimit || reading.Memory >= MemoryLimit || reading.Disk >= DiskLimit ? HealthStatus.Warning : HealthStatus.Online;
    }

    /// <summary>The reason a server needs attention, or null.</summary>
    public static string? Issue(HealthSample sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        return sample switch
        {
            { Status: HealthStatus.Unreachable } => "Erişilemiyor",
            { Disk: >= DiskLimit } => $"Disk {sample.DiskMount} doluluk %{sample.Disk:0}",
            { Memory: >= MemoryLimit } => $"RAM %{sample.Memory:0}",
            { Cpu: >= CpuLimit } => $"CPU %{sample.Cpu:0}",
            _ => null,
        };
    }
}

/// <summary>
/// Agentless collection: one shell command per platform and a parser for its output. Linux reads
/// /proc and df (CPU from two /proc/stat samples one second apart); Windows uses PowerShell/CIM.
/// </summary>
public static class HealthScripts
{
    public const string Linux =
        "echo @@uptime; cat /proc/uptime; echo @@load; cat /proc/loadavg; echo @@stat1; head -n1 /proc/stat; sleep 1; " +
        "echo @@stat2; head -n1 /proc/stat; echo @@mem; grep -E '^(MemTotal|MemAvailable):' /proc/meminfo; echo @@df; df -P -k 2>/dev/null";

    private const string WindowsScript =
        "$p=(Get-CimInstance Win32_Processor | Measure-Object -Property LoadPercentage -Average).Average; " +
        "$o=Get-CimInstance Win32_OperatingSystem; " +
        "$d=@(Get-CimInstance Win32_LogicalDisk -Filter 'DriveType=3' | ForEach-Object { @{m=$_.DeviceID; s=$_.Size; f=$_.FreeSpace} }); " +
        "@{cpu=$p; memTotal=$o.TotalVisibleMemorySize; memFree=$o.FreePhysicalMemory; " +
        "uptime=((Get-Date) - $o.LastBootUpTime).TotalSeconds; disks=$d} | ConvertTo-Json -Compress -Depth 3";

    /// <summary>
    /// PowerShell with the script base64-encoded, so it passes unchanged whether the OpenSSH default
    /// shell is cmd.exe or PowerShell (which would otherwise expand the $ variables itself).
    /// </summary>
    public static string Windows => "powershell " + WindowsArguments;

    /// <summary>The arguments of <see cref="Windows"/>, for WinRM, which starts powershell itself.</summary>
    public static string WindowsArguments { get; } =
        "-NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(WindowsScript));

    private static readonly string[] IgnoredMounts = ["/dev", "/proc", "/sys", "/run", "/snap", "/var/lib/docker", "/boot/efi", "/etc"];

    /// <summary>Parses the output of <see cref="Linux"/>; null when it is not that output.</summary>
    public static HealthReading? ParseLinux(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var sections = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        List<string>? current = null;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("@@", StringComparison.Ordinal)) sections[line[2..]] = current = [];
            else if (line.Length > 0) current?.Add(line);
        }
        if (!sections.TryGetValue("stat1", out var stat1) || !sections.TryGetValue("stat2", out var stat2) || stat1.Count == 0 || stat2.Count == 0)
            return null;

        try
        {
            var cpu = CpuPercent(stat1[0], stat2[0]);
            var mem = sections.GetValueOrDefault("mem") ?? [];
            double Kb(string key) => Number(mem.First(l => l.StartsWith(key, StringComparison.Ordinal)).Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]);
            var total = Kb("MemTotal:");
            var memory = total > 0 ? 100 * (total - Kb("MemAvailable:")) / total : 0;

            var uptime = TimeSpan.FromSeconds(Number(sections["uptime"][0].Split(' ')[0]));
            double? load = sections.TryGetValue("load", out var loadLines) && loadLines.Count > 0 ? Number(loadLines[0].Split(' ')[0]) : null;
            var (disk, mount) = FullestMount(sections.GetValueOrDefault("df") ?? []);
            return new HealthReading(Math.Round(cpu, 1), Math.Round(memory, 1), disk, mount, load, uptime);
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or IndexOutOfRangeException or KeyNotFoundException)
        {
            return null;
        }
    }

    private static double CpuPercent(string first, string second)
    {
        static (double Idle, double Total) Parse(string line)
        {
            var values = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Take(8).Select(Number).ToArray();
            return (values[3] + (values.Length > 4 ? values[4] : 0), values.Sum());
        }
        var (idle1, total1) = Parse(first);
        var (idle2, total2) = Parse(second);
        var total = total2 - total1;
        return total <= 0 ? 0 : Math.Clamp(100 * (1 - (idle2 - idle1) / total), 0, 100);
    }

    /// <summary>
    /// The fullest real filesystem in POSIX df output. Pseudo and system mounts are skipped, as are
    /// container bind mounts of single files (/etc/hosts); on a tie the first mount (usually /) wins.
    /// </summary>
    private static (double Percent, string Mount) FullestMount(List<string> lines)
    {
        var best = (Percent: 0.0, Mount: "/");
        foreach (var line in lines.Skip(1))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 6) continue;
            var (fs, mount) = (parts[0], parts[5]);
            if (fs is "tmpfs" or "devtmpfs" or "udev" or "shm" or "none" || fs.StartsWith("/dev/loop", StringComparison.Ordinal)) continue;
            if (IgnoredMounts.Any(m => mount == m || mount.StartsWith(m + "/", StringComparison.Ordinal))) continue;
            if (!parts[4].EndsWith('%')) continue;
            var percent = Number(parts[4].TrimEnd('%'));
            if (percent > best.Percent || best.Percent == 0) best = (percent, mount);
        }
        return best;
    }

    /// <summary>Parses the JSON printed by <see cref="Windows"/>; null when it is not that output.</summary>
    public static HealthReading? ParseWindows(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var start = output.IndexOf('{', StringComparison.Ordinal);
        if (start < 0) return null;
        try
        {
            using var json = JsonDocument.Parse(output[start..]);
            var root = json.RootElement;
            var total = root.GetProperty("memTotal").GetDouble();
            var memory = total > 0 ? 100 * (total - root.GetProperty("memFree").GetDouble()) / total : 0;
            var best = (Percent: 0.0, Mount: "C:");
            var disks = root.GetProperty("disks");
            foreach (var disk in disks.ValueKind == JsonValueKind.Array ? disks.EnumerateArray() : Enumerable.Repeat(disks, 1))
            {
                var size = disk.GetProperty("s").GetDouble();
                if (size <= 0) continue;
                var percent = Math.Round(100 * (size - disk.GetProperty("f").GetDouble()) / size);
                if (percent >= best.Percent) best = (percent, disk.GetProperty("m").GetString() ?? "?");
            }
            var cpu = root.GetProperty("cpu").ValueKind == JsonValueKind.Number ? root.GetProperty("cpu").GetDouble() : 0;
            return new HealthReading(Math.Round(cpu, 1), Math.Round(memory, 1), best.Percent, best.Mount, null,
                TimeSpan.FromSeconds(root.GetProperty("uptime").GetDouble()));
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static double Number(string text) => double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
}

public interface IHealthRepository
{
    Task AddAsync(IReadOnlyList<HealthSample> samples, CancellationToken cancellationToken = default);

    /// <summary>Samples taken at or after <paramref name="since"/>, oldest first.</summary>
    Task<IReadOnlyList<HealthSample>> LoadSinceAsync(DateTimeOffset since, CancellationToken cancellationToken = default);

    /// <summary>Deletes samples older than <paramref name="before"/>.</summary>
    Task PruneAsync(DateTimeOffset before, CancellationToken cancellationToken = default);
}
