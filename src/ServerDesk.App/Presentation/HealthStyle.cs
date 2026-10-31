using Avalonia.Media;
using Avalonia.Media.Immutable;
using ServerDesk.Core.Health;

namespace ServerDesk.App.Presentation;

/// <summary>One usage bar (design: barSet): label, "%42" and a 0–100 value colored by threshold.</summary>
public sealed record HealthBar(string Label, string ValueText, double Value, IBrush Color);

/// <summary>One column of the CPU history chart; <see cref="Height"/> is in pixels.</summary>
public sealed record SparkBar(double Height, IBrush Color, string Tip);

/// <summary>Colors and texts for health data (design: statusColor, barC).</summary>
public static class HealthStyle
{
    public const double SparkHeight = 64;
    public const int SparkColumns = 48;

    public static readonly IImmutableSolidColorBrush Green = new ImmutableSolidColorBrush(Color.Parse("#34C759"));
    public static readonly IImmutableSolidColorBrush Orange = new ImmutableSolidColorBrush(Color.Parse("#FF9F0A"));
    public static readonly IImmutableSolidColorBrush Red = new ImmutableSolidColorBrush(Color.Parse("#FF3B30"));
    public static readonly IImmutableSolidColorBrush Gray = new ImmutableSolidColorBrush(Color.Parse("#8E8E93"));

    public static IBrush StatusBrush(HealthSample? sample) => sample?.Status switch
    {
        HealthStatus.Online => Green,
        HealthStatus.Warning => Orange,
        HealthStatus.Unreachable => Red,
        _ => Gray,
    };

    public static string StatusText(HealthSample? sample) => sample?.Status switch
    {
        null => "Durum bilinmiyor",
        HealthStatus.Online when !sample.HasMetrics => "Çevrimiçi · metrik yok",
        HealthStatus.Online => "Çevrimiçi",
        HealthStatus.Warning => "Eşik aşıldı",
        HealthStatus.Unreachable => "Erişilemiyor",
        _ => "Durum bilinmiyor",
    };

    private static IBrush BarColor(double value, double limit) => value >= limit ? Red : value >= limit - 15 ? Orange : Green;

    public static IReadOnlyList<HealthBar> Bars(HealthSample? sample)
    {
        HealthBar Bar(string label, double? value, double limit) =>
            value is { } v ? new HealthBar(label, $"%{v:0}", v, BarColor(v, limit)) : new HealthBar(label, "—", 0, Gray);
        return
        [
            Bar("CPU", sample?.Cpu, HealthRules.CpuLimit),
            Bar("RAM", sample?.Memory, HealthRules.MemoryLimit),
            Bar("Disk", sample?.Disk, HealthRules.DiskLimit),
        ];
    }

    /// <summary>Average CPU per 30-minute slot over the last 24 hours; empty slots have no height.</summary>
    public static IReadOnlyList<SparkBar> Spark(IReadOnlyList<HealthSample> history, DateTimeOffset now)
    {
        var slot = HealthRules.Retention / SparkColumns;
        var start = now - HealthRules.Retention;
        var bars = new List<SparkBar>(SparkColumns);
        for (var i = 0; i < SparkColumns; i++)
        {
            var from = start + slot * i;
            var to = from + slot;
            var values = history.Where(s => s.At >= from && s.At < to && s.Cpu is not null).Select(s => s.Cpu!.Value).ToList();
            if (values.Count == 0)
            {
                bars.Add(new SparkBar(0, Gray, ""));
                continue;
            }
            var average = values.Average();
            bars.Add(new SparkBar(Math.Max(2, SparkHeight * average / 100), BarColor(average, HealthRules.CpuLimit),
                $"{from.ToLocalTime():HH:mm} · CPU %{average:0}"));
        }
        return bars;
    }

    public static string Ago(DateTimeOffset at, DateTimeOffset now)
    {
        var elapsed = now - at;
        return elapsed.TotalSeconds < 60 ? "az önce"
            : elapsed.TotalMinutes < 60 ? $"{(int)elapsed.TotalMinutes} dk önce"
            : elapsed.TotalHours < 24 ? $"{(int)elapsed.TotalHours} sa önce"
            : $"{(int)elapsed.TotalDays} gün önce";
    }

    public static string Uptime(TimeSpan uptime) => uptime.TotalDays >= 1
        ? $"{(int)uptime.TotalDays} gün {uptime.Hours} sa"
        : $"{uptime.Hours} sa {uptime.Minutes} dk";
}
