using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerDesk.App.Presentation;
using ServerDesk.Core.Inventory;
using ServerDesk.Infrastructure.Ssh;

namespace ServerDesk.App.ViewModels;

/// <summary>What the terminal view gives the session: a way to draw output and paste.</summary>
public interface ITerminalSurface
{
    Task WriteAsync(byte[] data);

    Task PasteAsync(string text);

    void Focus();
}

public enum SessionState
{
    Waiting,
    Connecting,
    Connected,
    Closed,
}

/// <summary>
/// One SSH tab (design: sessions/panes). Connects once the terminal page reports its size, then
/// moves output to the surface in 256 KB chunks on the UI thread.
/// </summary>
public sealed partial class TerminalSessionViewModel : ObservableObject, IDisposable
{
    private const int MaxChunkBytes = 256 * 1024;

    private static readonly IBrush Green = new SolidColorBrush(Color.Parse("#34C759"));
    private static readonly IBrush Amber = new SolidColorBrush(Color.Parse("#FF9F0A"));
    private static readonly IBrush Gray = new SolidColorBrush(Color.Parse("#555555"));

    private readonly SshTarget _target;
    private readonly SshAuth _auth;
    private readonly Func<SshHostKey, Task<bool>> _verifyHostKey;
    private readonly Action<TerminalSessionViewModel> _saveToInventory;
    private readonly object _flushGate = new();
    private SshTerminalSession? _session;
    private ITerminalSurface? _surface;
    private bool _flushScheduled;
    private int _columns = 80;
    private int _rows = 24;

    public TerminalSessionViewModel(string title, ServerEnvironment environment, bool isSaved, SshTarget target, SshAuth auth,
        Func<SshHostKey, Task<bool>> verifyHostKey, Action<TerminalSessionViewModel> saveToInventory)
    {
        Title = title;
        Environment = EnvironmentStyle.For(environment);
        IsProduction = environment == ServerEnvironment.Production;
        IsSaveOffered = !isSaved;
        _target = target;
        _auth = auth;
        _verifyHostKey = verifyHostKey;
        _saveToInventory = saveToInventory;
    }

    public Guid Id { get; } = Guid.NewGuid();

    public string Title { get; }

    public string Kind => "SSH";

    public EnvironmentStyle Environment { get; }

    public bool IsProduction { get; }

    public SshTarget Target => _target;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(StatusDot), nameof(IsClosed), nameof(TabColor))]
    public partial SessionState State { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    public partial string? CloseReason { get; private set; }

    [ObservableProperty]
    public partial string Meta { get; private set; } = "";

    /// <summary>Design: "kayıtlı değil. Envantere ekleyin" bar for Quick Connect targets.</summary>
    [ObservableProperty]
    public partial bool IsSaveOffered { get; set; }

    [ObservableProperty]
    public partial bool IsActive { get; set; }

    public bool IsClosed => State == SessionState.Closed;

    public IBrush TabColor => IsClosed ? new SolidColorBrush(Color.Parse("#8E8E93")) : Environment.Color;

    public string StatusText => State switch
    {
        SessionState.Waiting or SessionState.Connecting => "Bağlanıyor…",
        SessionState.Connected => $"SSH · {_target.Username}@{_target.Host}" + (_target.Port == 22 ? "" : $":{_target.Port}"),
        _ => CloseReason ?? "Bağlantı kapalı",
    };

    public IBrush StatusDot => State switch
    {
        SessionState.Connected => Green,
        SessionState.Waiting or SessionState.Connecting => Amber,
        _ => Gray,
    };

    /// <summary>The view is ready; the first call starts the connection at the terminal's size.</summary>
    public void Attach(ITerminalSurface surface, int columns, int rows)
    {
        _surface = surface;
        _columns = columns;
        _rows = rows;
        if (State == SessionState.Waiting) _ = ConnectAsync();
        else ScheduleFlush();
    }

    private async Task ConnectAsync()
    {
        State = SessionState.Connecting;
        await WriteLocalAsync($"\x1b[90mssh {_target.Username}@{_target.Host} -p {_target.Port}\x1b[0m\r\n");
        var session = new SshTerminalSession(_target, _auth, _verifyHostKey);
        session.OutputAvailable += ScheduleFlush;
        session.Closed += reason => Dispatcher.UIThread.Post(() => OnClosed(reason));
        _session = session;
        try
        {
            await session.ConnectAsync(_columns, _rows, CancellationToken.None);
            State = SessionState.Connected;
            Meta = $"{session.HostKey?.Algorithm} · {_columns}×{_rows}";
        }
        catch (SshSessionException ex)
        {
            OnClosed(ex.Message);
            await WriteLocalAsync($"\r\n\x1b[31m{ex.Message}\x1b[0m\r\n");
        }
    }

    private async Task WriteLocalAsync(string text)
    {
        if (_surface is not null) await _surface.WriteAsync(System.Text.Encoding.UTF8.GetBytes(text));
    }

    private void OnClosed(string reason)
    {
        if (State == SessionState.Closed) return;
        CloseReason = reason;
        State = SessionState.Closed;
    }

    public void Input(string data)
    {
        if (State == SessionState.Connected) _session?.Write(data);
    }

    public void Resize(int columns, int rows)
    {
        _columns = columns;
        _rows = rows;
        _session?.Resize(columns, rows);
        if (State == SessionState.Connected) Meta = $"{_session?.HostKey?.Algorithm} · {columns}×{rows}";
    }

    private void ScheduleFlush()
    {
        lock (_flushGate)
        {
            if (_flushScheduled) return;
            _flushScheduled = true;
        }
        Dispatcher.UIThread.Post(() => _ = FlushAsync(), DispatcherPriority.Background);
    }

    private async Task FlushAsync()
    {
        if (_surface is { } surface)
        {
            // Awaiting each write keeps the webview from queueing unbounded script calls.
            while (_session?.TryDrain(MaxChunkBytes) is { } chunk)
                await surface.WriteAsync(chunk);
        }

        lock (_flushGate) _flushScheduled = false;
        if (_surface is not null && _session?.HasPending == true) ScheduleFlush();
    }

    [RelayCommand]
    private async Task ReconnectAsync()
    {
        _session?.Dispose();
        _session = null;
        CloseReason = null;
        State = SessionState.Waiting;
        await WriteLocalAsync("\r\n");
        await ConnectAsync();
    }

    [RelayCommand]
    private void SaveToInventory() => _saveToInventory(this);

    [RelayCommand]
    private void DismissSaveOffer() => IsSaveOffered = false;

    public void Dispose()
    {
        _session?.Dispose();
        _session = null;
        _surface = null;
    }
}
