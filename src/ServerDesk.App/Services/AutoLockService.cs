using System.Diagnostics;
using Avalonia.Threading;
using ServerDesk.Core.Settings;

namespace ServerDesk.App.Services;

/// <summary>
/// Locks the vault after the idle time in the settings, and (with "Uykuda kilitle") when the computer
/// sleeps or the screen locks. Activity is reported by the window and by the terminal, whose web
/// view takes the keys the window never sees.
/// </summary>
public sealed class AutoLockService : IDisposable
{
    /// <summary>How much more the wall clock may advance than the monotonic one before it counts as sleep.</summary>
    internal static readonly TimeSpan SleepGap = TimeSpan.FromSeconds(30);

    private readonly VaultService _vault;
    private readonly Func<AppSettings> _settings;
    private readonly Func<DateTimeOffset> _wallClock;
    private readonly Func<TimeSpan> _monotonic;
    private readonly Func<bool> _screenLocked;
    private readonly DispatcherTimer? _timer;
    private DateTimeOffset _lastActivity;
    private DateTimeOffset _lastWall;
    private TimeSpan _lastMonotonic;

    /// <param name="wallClock">Real time (keeps running while the computer sleeps).</param>
    /// <param name="monotonic">
    /// Time that stops during sleep (macOS: Stopwatch). On Windows sleep comes from system events.
    /// </param>
    /// <param name="startTimer">False in tests, which call <see cref="Check"/> themselves.</param>
    public AutoLockService(VaultService vault, Func<AppSettings> settings, Func<DateTimeOffset>? wallClock = null, Func<TimeSpan>? monotonic = null,
        Func<bool>? screenLocked = null, bool startTimer = true)
    {
        ArgumentNullException.ThrowIfNull(vault);
        ArgumentNullException.ThrowIfNull(settings);
        _vault = vault;
        _settings = settings;
        _wallClock = wallClock ?? (() => DateTimeOffset.UtcNow);
        var stopwatch = Stopwatch.StartNew();
        _monotonic = monotonic ?? (() => stopwatch.Elapsed);
        _screenLocked = screenLocked ?? Infrastructure.Platform.ScreenLock.IsLocked;
        Reset();
        _vault.StateChanged += (_, _) => Reset();

        if (startTimer)
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _timer.Tick += (_, _) => Check();
            _timer.Start();
        }
        if (OperatingSystem.IsWindows() && startTimer) WatchWindowsEvents();
    }

    /// <summary>Why the vault was locked last, for the lock screen; null after a manual lock.</summary>
    public string? LastReason { get; private set; }

    public void NoteActivity() => _lastActivity = _wallClock();

    /// <summary>One look at the idle time, sleep and the screen lock (every few seconds).</summary>
    public void Check()
    {
        var wall = _wallClock();
        var monotonic = _monotonic();
        var slept = (wall - _lastWall) - (monotonic - _lastMonotonic) > SleepGap;
        _lastWall = wall;
        _lastMonotonic = monotonic;
        if (!_vault.IsUnlocked) return;

        var settings = _settings();
        if (settings.LockOnSleep && slept)
            Lock("Bilgisayar uykudan uyandığı için kilitlendi.");
        else if (settings.LockOnSleep && _screenLocked())
            Lock("Ekran kilitlendiği için kilitlendi.");
        else if (settings.AutoLockMinutes > 0 && wall - _lastActivity >= TimeSpan.FromMinutes(settings.AutoLockMinutes))
            Lock($"{settings.AutoLockMinutes} dakika işlem yapılmadığı için kilitlendi.");
    }

    private void Lock(string reason)
    {
        LastReason = reason;
        _vault.Lock();
    }

    private void Reset()
    {
        _lastActivity = _wallClock();
        _lastWall = _lastActivity;
        _lastMonotonic = _monotonic();
        if (_vault.IsUnlocked) LastReason = null;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private void WatchWindowsEvents()
    {
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
        Microsoft.Win32.SystemEvents.SessionSwitch += OnSessionSwitch;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private void OnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Suspend)
            Dispatcher.UIThread.Post(() => LockIfAllowed("Bilgisayar uykuya geçtiği için kilitlendi."));
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private void OnSessionSwitch(object? sender, Microsoft.Win32.SessionSwitchEventArgs e)
    {
        if (e.Reason is Microsoft.Win32.SessionSwitchReason.SessionLock or Microsoft.Win32.SessionSwitchReason.ConsoleDisconnect)
            Dispatcher.UIThread.Post(() => LockIfAllowed("Windows oturumu kilitlendiği için kilitlendi."));
    }

    private void LockIfAllowed(string reason)
    {
        if (_vault.IsUnlocked && _settings().LockOnSleep) Lock(reason);
    }

    public void Dispose()
    {
        _timer?.Stop();
        if (OperatingSystem.IsWindows() && _timer is not null) UnwatchWindowsEvents();
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private void UnwatchWindowsEvents()
    {
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        Microsoft.Win32.SystemEvents.SessionSwitch -= OnSessionSwitch;
    }
}
