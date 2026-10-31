using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace TerminalSpike;

/// <summary>
/// One interactive SSH shell. Output is buffered off the UI thread; the consumer drains it with
/// <see cref="TryDrain"/> and the reader blocks while the buffer is full (backpressure).
/// </summary>
internal sealed class SshTerminalSession : IDisposable
{
    private const int MaxBufferedBytes = 4 * 1024 * 1024;

    private readonly SshClient _client;
    private readonly object _gate = new();
    private readonly MemoryStream _pending = new();
    private ShellStream? _shell;
    private Thread? _reader;
    private bool _disposed;

    public SshTerminalSession(string host, int port, string user, string privateKeyPath)
    {
        var key = new PrivateKeyFile(privateKeyPath);
        _client = new SshClient(new ConnectionInfo(host, port, user, new PrivateKeyAuthenticationMethod(user, key)));

        // Spike only: trust any host key and surface the fingerprint. The product needs known_hosts handling.
        _client.HostKeyReceived += (_, e) =>
        {
            HostKeyFingerprint = $"{e.HostKeyName} SHA256:{e.FingerPrintSHA256}";
            e.CanTrust = true;
        };
    }

    public string? HostKeyFingerprint { get; private set; }

    /// <summary>Raised on the reader thread when output is buffered.</summary>
    public event Action? OutputAvailable;

    /// <summary>Raised on the reader thread when the remote shell ends or fails.</summary>
    public event Action<string>? Closed;

    public async Task ConnectAsync(int columns, int rows, CancellationToken cancellationToken)
    {
        await _client.ConnectAsync(cancellationToken).ConfigureAwait(false);

        var modes = new Dictionary<TerminalModes, uint> { [TerminalModes.IUTF8] = 1 };
        _shell = _client.CreateShellStream("xterm-256color", (uint)columns, (uint)rows, 0, 0, 64 * 1024, modes);

        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "ssh-reader" };
        _reader.Start();
    }

    public void Write(string data)
    {
        if (_shell is null) return;
        var bytes = Encoding.UTF8.GetBytes(data);
        _shell.Write(bytes, 0, bytes.Length);
        _shell.Flush();
    }

    public void Resize(int columns, int rows) => _shell?.ChangeWindowSize((uint)columns, (uint)rows, 0, 0);

    public bool HasPending
    {
        get { lock (_gate) return _pending.Length > 0; }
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

            Closed?.Invoke("Oturum kapandı");
        }
        catch (Exception ex) when (ex is SshException or ObjectDisposedException or IOException)
        {
            if (!_disposed) Closed?.Invoke($"Bağlantı hatası: {ex.Message}");
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            Monitor.PulseAll(_gate);
        }

        _shell?.Dispose();
        _client.Dispose();
    }
}
