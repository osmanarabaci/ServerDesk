namespace ServerDesk.Core.Settings;

/// <summary>Stored as its name (Migrations/008_settings.sql keeps the settings as JSON).</summary>
public enum ThemeChoice
{
    System,
    Light,
    Dark,
}

/// <summary>User preferences (Ayarlar). Missing or out-of-range values fall back to the defaults.</summary>
public sealed record AppSettings(
    int AutoLockMinutes = 15,
    bool LockOnSleep = true,
    bool UpdateChecks = true,
    int HealthIntervalMinutes = 5,
    ThemeChoice Theme = ThemeChoice.System,
    double TerminalFontSize = 12.5)
{
    /// <summary>Choices offered in the settings sheet; 0 is "never".</summary>
    public static IReadOnlyList<int> AutoLockChoices { get; } = [1, 5, 15, 30, 60, 0];

    /// <summary>0 turns the scheduled scan off.</summary>
    public static IReadOnlyList<int> HealthIntervalChoices { get; } = [5, 15, 30, 0];

    public const double MinFontSize = 10;

    public const double MaxFontSize = 20;

    /// <summary>The settings with every value inside its allowed range.</summary>
    public AppSettings Normalized()
    {
        var defaults = new AppSettings();
        return this with
        {
            AutoLockMinutes = AutoLockChoices.Contains(AutoLockMinutes) ? AutoLockMinutes : defaults.AutoLockMinutes,
            HealthIntervalMinutes = HealthIntervalChoices.Contains(HealthIntervalMinutes) ? HealthIntervalMinutes : defaults.HealthIntervalMinutes,
            Theme = Enum.IsDefined(Theme) ? Theme : defaults.Theme,
            TerminalFontSize = double.IsFinite(TerminalFontSize) ? Math.Clamp(Math.Round(TerminalFontSize * 2) / 2, MinFontSize, MaxFontSize) : defaults.TerminalFontSize,
        };
    }
}

public interface ISettingsRepository
{
    /// <summary>The stored settings, normalized; the defaults when none are stored or they cannot be read.</summary>
    Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default);

    Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default);
}
