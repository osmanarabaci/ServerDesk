using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerDesk.App.Presentation;
using ServerDesk.Core.Inventory;
using ServerDesk.Infrastructure.Ssh;
using ServerDesk.Infrastructure.Terminal;

namespace ServerDesk.App.ViewModels;

/// <summary>What the terminal view gives the session: a way to draw output and paste.</summary>
public interface ITerminalSurface
{
    Task WriteAsync(byte[] data);

    Task PasteAsync(string text);

    void Focus();
}

/// <summary>
/// One terminal tab (design: sessions/panes): an SSH shell or a Kubernetes pod exec. Connects once
/// the terminal page reports its size, then moves output to the surface in 256 KB chunks on the UI
/// thread.
/// </summary>
public sealed partial class TerminalSessionViewModel : SessionViewModel
{
    private const int MaxChunkBytes = 256 * 1024;

    private readonly Func<TerminalBackend> _create;
    private readonly string _kind;
    private readonly string _banner;
    private readonly string _connectedText;
    private readonly object _flushGate = new();
    private TerminalBackend? _session;
    private CancellationTokenSource? _connecting;
    private ITerminalSurface? _surface;
    private bool _flushScheduled;
    private int _columns = 80;
    private int _rows = 24;

    public TerminalSessionViewModel(string title, ServerEnvironment environment, bool isSaved, SshTarget target, SshAuth auth,
        Func<SshHostKey, Task<bool>> verifyHostKey, Action<SessionViewModel> saveToInventory)
        : this(title, environment, isSaved, target.Host, target.Port, "SSH", () => new SshTerminalSession(target, auth, verifyHostKey),
            $"ssh {target.Username}@{target.Host} -p {target.Port}",
            $"SSH · {target.Username}@{target.Host}" + (target.Port == 22 ? "" : $":{target.Port}"), saveToInventory)
    {
    }

    private TerminalSessionViewModel(string title, ServerEnvironment environment, bool isSaved, string host, int port, string kind,
        Func<TerminalBackend> create, string banner, string connectedText, Action<SessionViewModel> saveToInventory)
        : base(title, environment, isSaved, host, port, saveToInventory)
    {
        _kind = kind;
        _create = create;
        _banner = banner;
        _connectedText = connectedText;
    }

    /// <summary>A tab on a Kubernetes pod (exec over the API, not SSH); never offered for the inventory.</summary>
    public static TerminalSessionViewModel ForPod(string title, ServerEnvironment environment, string context, string banner,
        Func<TerminalBackend> create) =>
        new(title, environment, isSaved: true, context, 0, "K8s", create, banner, $"Kubernetes · {context}", _ => { });

    public override string Kind => _kind;

    /// <summary>
    /// Run in place of the login shell once connected (e.g. <c>docker exec -it …</c>); leaving it
    /// ends the session. Such sessions are not saved in workspaces.
    /// </summary>
    public string? InitialCommand { get; init; }

    /// <summary>
    /// Checked before Enter (text = the line on screen) or a multi-line paste is sent; returns
    /// whether to send. Null sends everything as typed.
    /// </summary>
    public Func<TerminalSessionViewModel, string, bool, Task<bool>>? InputGuard { get; set; }

    protected override string ConnectedText => _connectedText;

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
        await WriteLocalAsync($"\x1b[90m{_banner}\x1b[0m\r\n");
        if (_isDisposed) return;
        using var cancel = new CancellationTokenSource();
        _connecting = cancel;
        TerminalBackend? session = null;
        try
        {
            var created = session = _create();
            created.OutputAvailable += ScheduleFlush;
            // A session replaced by "Yeniden bağlan" must not close the new one.
            created.Closed += reason => Dispatcher.UIThread.Post(() =>
            {
                if (_session == created) OnClosed(reason);
            });
            _session = created;
            await created.ConnectAsync(_columns, _rows, cancel.Token);
            if (_session != created) return; // the tab was closed meanwhile
            State = SessionState.Connected;
            if (InitialCommand is { } command) session.Write("exec " + command + "\n");
            Meta = $"{session.Description} · {_columns}×{_rows}";
        }
        catch (Exception ex)
        {
            // Anything else left uncaught here would leave the tab at "Bağlanıyor…" for good.
            if (_isDisposed || _session != session) return;
            session?.Dispose();
            var message = ex is SshSessionException or Infrastructure.Containers.KubeException ? ex.Message : $"Bağlantı kurulamadı: {ex.Message}";
            OnClosed(message);
            await WriteLocalAsync($"\r\n\x1b[31m{message}\x1b[0m\r\n");
        }
        finally
        {
            if (_connecting == cancel) _connecting = null;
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
        if (State == SessionState.Connected) Meta = $"{_session?.Description} · {columns}×{rows}";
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
        try
        {
            if (_surface is { } surface)
            {
                // Awaiting each write keeps the webview from queueing unbounded script calls.
                while (_session?.TryDrain(MaxChunkBytes) is { } chunk)
                    await surface.WriteAsync(chunk);
            }
        }
        finally
        {
            // Also after a failed write: otherwise the terminal would never show output again.
            lock (_flushGate) _flushScheduled = false;
        }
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

    private bool _isDisposed;

    public override void Dispose()
    {
        _isDisposed = true;
        _connecting?.Cancel();
        _session?.Dispose();
        _session = null;
        _surface = null;
    }
}
