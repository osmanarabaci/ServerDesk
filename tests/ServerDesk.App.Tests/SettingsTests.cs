using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Styling;
using ServerDesk.App.Services;
using ServerDesk.App.ViewModels;
using ServerDesk.Core.Settings;
using ServerDesk.Infrastructure.Inventory;

namespace ServerDesk.App.Tests;

public sealed class SettingsTests
{
    private static readonly KeyModifiers Command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;

    [AvaloniaFact]
    public async Task Sheet_ChangesApplyAtOnce_AndAreStored()
    {
        await using var app = await ShellHarness.StartAsync();
        Assert.True(app.Window.TryShortcut(Key.OemComma, ",", Command));
        var sheet = Assert.IsType<SettingsViewModel>(app.Shell.ActiveSheet);
        app.Snapshot("130-settings");

        sheet.Theme = sheet.ThemeChoices.Single(t => t.Value == ThemeChoice.Dark);
        sheet.HealthInterval = sheet.HealthChoices.Single(h => h.Value == 0);
        sheet.AutoLock = sheet.AutoLockChoices.Single(a => a.Value == 5);
        sheet.FontSize = 15;
        sheet.LockOnSleep = false;
        await Task.Delay(50, TestContext.Current.CancellationToken); // the store write is not awaited by the setters

        Assert.Equal(ThemeVariant.Dark, Application.Current!.RequestedThemeVariant);
        Assert.True(app.Shell.IsDark);
        Assert.Null(app.Health.ScanInterval);
        Assert.Equal(15, app.Shell.TerminalFontSize);
        Assert.Equal("15 px", sheet.FontSizeText);
        app.Snapshot("131-settings-dark");

        var stored = await new SqliteSettingsRepository(app.Database).LoadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(new AppSettings(AutoLockMinutes: 5, LockOnSleep: false, HealthIntervalMinutes: 0, Theme: ThemeChoice.Dark, TerminalFontSize: 15), stored);

        app.Shell.DismissCommand.Execute(null);
        await app.Settings.UpdateAsync(s => s with { Theme = ThemeChoice.System });
        Assert.Equal(ThemeVariant.Default, Application.Current!.RequestedThemeVariant);
        Application.Current!.RequestedThemeVariant = ThemeVariant.Light; // leave the shared app as other tests expect it
    }

    [AvaloniaFact]
    public async Task ThemeButton_StoresAnExplicitChoice()
    {
        await using var app = await ShellHarness.StartAsync();
        var dark = app.Shell.IsDark;
        app.Shell.ToggleThemeCommand.Execute(null);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(dark ? ThemeChoice.Light : ThemeChoice.Dark, app.Settings.Current.Theme);
        Assert.NotEqual(dark, app.Shell.IsDark);
        Application.Current!.RequestedThemeVariant = ThemeVariant.Light;
    }
}

/// <summary>The auto-lock on fake clocks: idle time, sleep (wall clock jumps past the monotonic one) and the screen lock.</summary>
public sealed class AutoLockTests
{
    private sealed class Clocks
    {
        public DateTimeOffset Wall { get; set; } = new(2026, 11, 1, 9, 0, 0, TimeSpan.Zero);

        public TimeSpan Monotonic { get; set; }

        public bool ScreenLocked { get; set; }

        public void Advance(TimeSpan time, bool asleep = false)
        {
            Wall += time;
            if (!asleep) Monotonic += time;
        }
    }

    private static async Task<(ShellHarness App, AutoLockService Lock, Clocks Clocks)> StartAsync(AppSettings settings)
    {
        var app = await ShellHarness.StartAsync();
        await app.Settings.UpdateAsync(_ => settings);
        var clocks = new Clocks();
        var autoLock = new AutoLockService(app.Vault, () => app.Settings.Current, () => clocks.Wall, () => clocks.Monotonic, () => clocks.ScreenLocked, startTimer: false);
        return (app, autoLock, clocks);
    }

    [AvaloniaFact]
    public async Task Idle_LocksAfterTheSetTime_ActivityPostpones()
    {
        var (app, autoLock, clocks) = await StartAsync(new AppSettings(AutoLockMinutes: 15));
        await using var _ = app;
        using var __ = autoLock;

        clocks.Advance(TimeSpan.FromMinutes(14));
        autoLock.Check();
        Assert.True(app.Vault.IsUnlocked);
        autoLock.NoteActivity();
        clocks.Advance(TimeSpan.FromMinutes(14));
        autoLock.Check();
        Assert.True(app.Vault.IsUnlocked);
        clocks.Advance(TimeSpan.FromMinutes(1));
        autoLock.Check();
        Assert.False(app.Vault.IsUnlocked);
        Assert.Equal("15 dakika işlem yapılmadığı için kilitlendi.", autoLock.LastReason);
    }

    [AvaloniaFact]
    public async Task Never_DoesNotLockOnIdle()
    {
        var (app, autoLock, clocks) = await StartAsync(new AppSettings(AutoLockMinutes: 0));
        await using var _ = app;
        using var __ = autoLock;
        clocks.Advance(TimeSpan.FromHours(10));
        autoLock.Check();
        Assert.True(app.Vault.IsUnlocked);
    }

    [AvaloniaFact]
    public async Task Sleep_AndScreenLock_LockOnlyWhenEnabled()
    {
        var (app, autoLock, clocks) = await StartAsync(new AppSettings(AutoLockMinutes: 0, LockOnSleep: false));
        await using var _ = app;
        using var __ = autoLock;

        clocks.Advance(TimeSpan.FromHours(2), asleep: true);
        clocks.ScreenLocked = true;
        autoLock.Check();
        Assert.True(app.Vault.IsUnlocked);

        await app.Settings.UpdateAsync(s => s with { LockOnSleep = true });
        clocks.ScreenLocked = false;
        clocks.Advance(TimeSpan.FromSeconds(5)); // an ordinary tick: no sleep
        autoLock.Check();
        Assert.True(app.Vault.IsUnlocked);
        clocks.Advance(TimeSpan.FromMinutes(40), asleep: true);
        autoLock.Check();
        Assert.False(app.Vault.IsUnlocked);
        Assert.Contains("uykudan", autoLock.LastReason, StringComparison.Ordinal);

        await app.Vault.UnlockAsync("test-parolası-1");
        clocks.ScreenLocked = true;
        autoLock.Check();
        Assert.False(app.Vault.IsUnlocked);
        Assert.Contains("Ekran", autoLock.LastReason, StringComparison.Ordinal);
    }
}
