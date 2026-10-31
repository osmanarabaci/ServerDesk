using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerDesk.Core.Settings;

namespace ServerDesk.App.ViewModels;

/// <summary>A choice in minutes (0: never / off).</summary>
public sealed record MinutesChoice(int Value, string Label);

public sealed record ThemeOption(ThemeChoice Value, string Label);

/// <summary>Ayarlar (⌘,): every change applies and is stored at once.</summary>
public sealed partial class SettingsViewModel : ObservableObject, IPrompt<bool>
{
    private readonly TaskCompletionSource<bool> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ShellViewModel _shell;

    public SettingsViewModel(ShellViewModel shell)
    {
        ArgumentNullException.ThrowIfNull(shell);
        _shell = shell;
        var current = shell.Settings.Current;
        _autoLock = AutoLockChoices.First(c => c.Value == current.AutoLockMinutes);
        _healthInterval = HealthChoices.First(c => c.Value == current.HealthIntervalMinutes);
        _theme = ThemeChoices.First(c => c.Value == current.Theme);
    }

    private AppSettings Current => _shell.Settings.Current;

    private void Update(Func<AppSettings, AppSettings> change, params string[] properties)
    {
        _ = _shell.Settings.UpdateAsync(change);
        foreach (var property in properties) OnPropertyChanged(property);
    }

    public IReadOnlyList<MinutesChoice> AutoLockChoices { get; } = AppSettings.AutoLockChoices
        .Select(m => new MinutesChoice(m, m switch { 0 => "Hiçbir zaman", 60 => "1 saat", _ => $"{m} dakika" })).ToList();

    public IReadOnlyList<MinutesChoice> HealthChoices { get; } = AppSettings.HealthIntervalChoices
        .Select(m => new MinutesChoice(m, m == 0 ? "Kapalı" : $"{m} dakikada bir")).ToList();

    public IReadOnlyList<ThemeOption> ThemeChoices { get; } =
        [new(ThemeChoice.System, "Sistem"), new(ThemeChoice.Light, "Açık"), new(ThemeChoice.Dark, "Koyu")];

    private MinutesChoice _autoLock;

    public MinutesChoice AutoLock
    {
        get => _autoLock;
        set
        {
            if (value is null || value == _autoLock) return;
            _autoLock = value;
            Update(s => s with { AutoLockMinutes = value.Value }, nameof(AutoLock));
        }
    }

    public bool LockOnSleep
    {
        get => Current.LockOnSleep;
        set => Update(s => s with { LockOnSleep = value }, nameof(LockOnSleep));
    }

    private MinutesChoice _healthInterval;

    public MinutesChoice HealthInterval
    {
        get => _healthInterval;
        set
        {
            if (value is null || value == _healthInterval) return;
            _healthInterval = value;
            Update(s => s with { HealthIntervalMinutes = value.Value }, nameof(HealthInterval));
        }
    }

    private ThemeOption _theme;

    public ThemeOption Theme
    {
        get => _theme;
        set
        {
            if (value is null || value == _theme) return;
            _theme = value;
            Update(s => s with { Theme = value.Value }, nameof(Theme));
        }
    }

    public double FontSize
    {
        get => Current.TerminalFontSize;
        set => Update(s => s with { TerminalFontSize = value }, nameof(FontSize), nameof(FontSizeText));
    }

    public string FontSizeText => Current.TerminalFontSize.ToString("0.#", CultureInfo.CurrentCulture) + " px";

    public double MinFontSize => AppSettings.MinFontSize;

    public double MaxFontSize => AppSettings.MaxFontSize;

    public bool UpdateChecks
    {
        get => Current.UpdateChecks;
        set => Update(s => s with { UpdateChecks = value }, nameof(UpdateChecks));
    }

    public bool CanUpdate => _shell.CanUpdate;

    public string VersionText => _shell.CanUpdate ? $"ServerDesk {_shell.AppVersion}" : $"ServerDesk {_shell.AppVersion} · geliştirme sürümü, güncellenmez";

    [RelayCommand]
    private Task CheckNowAsync() => _shell.CheckForUpdatesNowAsync();

    public Task<bool> Result => _result.Task;

    [RelayCommand]
    public void Cancel() => _result.TrySetResult(false);
}
