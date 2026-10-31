using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace ServerDesk.Infrastructure.Ssh;

/// <summary>
/// One interactive SSH shell (from spikes/TerminalSpike). Output is buffered off the UI thread and
/// drained with <see cref="TryDrain"/>; the reader blocks while the buffer is full (backpressure).
/// </summary>
public sealed class SshTerminalSession : IDisposable
{
    private const int MaxBufferedBytes = 4 * 1024 * 1024;

    private readonly SshConnection _connection;
    private readonly object _gate = new();
    private readonly MemoryStream _pending = new();
    private ShellStream? _shell;
    private Thread? _reader;
    private bool _disposed;

    /// <param name="verifyHostKey">See <see cref="SshConnection"/>.</param>
    public SshTerminalSession(SshTarget target, SshAuth auth, Func<SshHostKey, Task<bool>> verifyHostKey) =>
        _connection = new SshConnection(target, auth, verifyHostKey);

    public SshHostKey? HostKey => _connection.HostKey;

    /// <summary>Raised on the reader thread when output is buffered.</summary>
    public event Action? OutputAvailable;

    /// <summary>Raised on the reader thread when the remote shell ends or fails.</summary>
    public event Action<string>? Closed;

    /// <exception cref="SshSessionException">Unreachable, host key rejected or authentication failed.</exception>
    public async Task ConnectAsync(int columns, int rows, CancellationToken cancellationToken)
    {
        await _connection.ConnectAsync(cancellationToken).ConfigureAwait(false);

        var modes = new Dictionary<TerminalModes, uint> { [TerminalModes.IUTF8] = 1 };
        _shell = _connection.Client.CreateShellStream("xterm-256color", (uint)columns, (uint)rows, 0, 0, 64 * 1024, modes);
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "ssh-reader" };
        _reader.Start();
    }

    /// <remarks>
    /// When the remote side ends the shell, SSH.NET disposes the stream before <see cref="Closed"/>
    /// reaches the UI; input and resizes in that window are dropped instead of throwing.
    /// </remarks>
    public void Write(string data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (_shell is null || _disposed) return;
        var bytes = Encoding.UTF8.GetBytes(data);
        try
        {
            _shell.Write(bytes, 0, bytes.Length);
            _shell.Flush();
        }
        catch (Exception ex) when (ex is ObjectDisposedException or SshException or IOException)
        {
            // The shell has ended; Closed reports it.
        }
    }

    public void Resize(int columns, int rows)
    {
        if (_disposed || _shell is null) return;
        try
        {
            _shell.ChangeWindowSize((uint)columns, (uint)rows, 0, 0);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or SshException or IOException)
        {
            // The shell has ended; Closed reports it.
        }
    }

    public bool HasPending
    {
        get
        {
            lock (_gate) return _pending.Length > 0;
        }
    }

    /// <summary>Takes up to <paramref name="maxBytes"/> buffered bytes; null when nothing is pending.</summary>
    public byte[]? TryDrain(int maxBytes)
    {
        lock (_gate)
        {
            if (_pending.Length == 0) return null;

            var buffer = _pending.GetBuffer();
            var count = (int)Math.Min(_pending.Length, maxBytes);
            var chunk = buffer.AsSpan(0, count).ToArray();

            var rest = (int)_pending.Length - count;
            Buffer.BlockCopy(buffer, count, buffer, 0, rest);
            _pending.SetLength(rest);

            Monitor.PulseAll(_gate);
            return chunk;
        }
    }

    private void ReadLoop()
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (true)
            {
                var read = _shell!.Read(buffer, 0, buffer.Length);
                if (read == 0) break;

                lock (_gate)
                {
                    while (_pending.Length >= MaxBufferedBytes && !_disposed) Monitor.Wait(_gate);
                    if (_disposed) return;
                    _pending.Write(buffer, 0, read);
                }

                OutputAvailable?.Invoke();
            }

            if (!_disposed) Closed?.Invoke("Oturum sonlandı.");
        }
        catch (Exception ex) when (ex is SshException or ObjectDisposedException or IOException)
        {
            if (!_disposed) Closed?.Invoke($"Bağlantı koptu: {ex.Message}");
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            Monitor.PulseAll(_gate);
        }

        _shell?.Dispose();
        _connection.Dispose();
        _pending.Dispose();
    }
}
