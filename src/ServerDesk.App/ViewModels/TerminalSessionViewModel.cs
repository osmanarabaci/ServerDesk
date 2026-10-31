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

/// <summary>
/// One SSH tab (design: sessions/panes). Connects once the terminal page reports its size, then
/// moves output to the surface in 256 KB chunks on the UI thread.
/// </summary>
public sealed partial class TerminalSessionViewModel : SessionViewModel
{
    private const int MaxChunkBytes = 256 * 1024;

    private readonly SshTarget _target;
    private readonly SshAuth _auth;
    private readonly Func<SshHostKey, Task<bool>> _verifyHostKey;
    private readonly object _flushGate = new();
    private SshTerminalSession? _session;
    private ITerminalSurface? _surface;
    private bool _flushScheduled;
    private int _columns = 80;
    private int _rows = 24;

    public TerminalSessionViewModel(string title, ServerEnvironment environment, bool isSaved, SshTarget target, SshAuth auth,
        Func<SshHostKey, Task<bool>> verifyHostKey, Action<SessionViewModel> saveToInventory)
        : base(title, environment, isSaved, target.Host, target.Port, saveToInventory)
    {
        _target = target;
        _auth = auth;
        _verifyHostKey = verifyHostKey;
    }

    public override string Kind => "SSH";

    public SshTarget Target => _target;

    /// <summary>
    /// Run in place of the login shell once connected (e.g. <c>docker exec -it …</c>); leaving it
    /// ends the session. Such sessions are not saved in workspaces.
    /// </summary>
    public string? InitialCommand { get; init; }

    /// <summary>
    /// Checked before Enter (text = the line on screen) or a multi-line paste is sent; returns
    /// whether to send. Null sends everything as typed.
    /// </summary>
    public Func<TerminalSessionViewModel, string, bool, Task<bool>>? InputGuard { get; init; }

    protected override string ConnectedText =>
        $"SSH · {_target.Username}@{_target.Host}" + (_target.Port == 22 ? "" : $":{_target.Port}");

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
            if (InitialCommand is { } command) session.Write("exec " + command + "\n");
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

    private void OnClosed(string reason) => MarkClosed(reason);

    public void Input(string data)
    {
        if (State == SessionState.Connected) _session?.Write(data);
    }

    /// <summary>Enter was pressed; <paramref name="line"/> is the input read from the screen.</summary>
    public async Task EnterAsync(string line)
    {
        if (State != SessionState.Connected) return;
        if (InputGuard is null || line.Trim().Length == 0 || await InputGuard(this, line, false)) Input("\r");
        else _surface?.Focus();
    }

    /// <summary>Pasted text containing line breaks, which would run as soon as it is sent.</summary>
    public async Task PasteLinesAsync(string data)
    {
        if (State != SessionState.Connected) return;
        if (InputGuard is null || await InputGuard(this, data, true)) Input(data);
        else _surface?.Focus();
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

    protected override async Task ReconnectCoreAsync()
    {
        _session?.Dispose();
        _session = null;
        CloseReason = null;
        State = SessionState.Waiting;
        await WriteLocalAsync("\r\n");
        await ConnectAsync();
    }

    public override void Dispose()
    {
        _session?.Dispose();
        _session = null;
        _surface = null;
    }
}
