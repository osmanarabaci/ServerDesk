namespace ServerDesk.Infrastructure.Terminal;

/// <summary>
/// What a terminal tab talks to: an SSH shell or a Kubernetes exec stream. Output is buffered off the
/// UI thread and drained with <see cref="TryDrain"/>; the reader blocks while the buffer is full
/// (backpressure). Input and resizes after the remote side has ended are dropped, not thrown.
/// </summary>
public abstract class TerminalBackend : IDisposable
{
    private const int MaxBufferedBytes = 4 * 1024 * 1024;

    private readonly object _gate = new();
    private readonly MemoryStream _pending = new();
    private Thread? _reader;

    protected bool IsDisposed { get; private set; }

    /// <summary>Shown in the status bar once connected (key algorithm, "exec", …).</summary>
    public abstract string Description { get; }

    /// <summary>Raised on the reader thread when output is buffered.</summary>
    public event Action? OutputAvailable;

    /// <summary>Raised on the reader thread when the remote side ends or fails.</summary>
    public event Action<string>? Closed;

    public abstract Task ConnectAsync(int columns, int rows, CancellationToken cancellationToken);

    public abstract void Write(string data);

    public abstract void Resize(int columns, int rows);

    public bool HasPending
    {
        get
        {
            lock (_gate) return !IsDisposed && _pending.Length > 0;
        }
    }

    /// <summary>Takes up to <paramref name="maxBytes"/> buffered bytes; null when nothing is pending.</summary>
    public byte[]? TryDrain(int maxBytes)
    {
        lock (_gate)
        {
            if (IsDisposed || _pending.Length == 0) return null;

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

    /// <summary>Starts copying <paramref name="output"/> into the buffer on a background thread.</summary>
    protected void StartReading(Stream output, string threadName)
    {
        ArgumentNullException.ThrowIfNull(output);
        _reader = new Thread(() => ReadLoop(output)) { IsBackground = true, Name = threadName };
        _reader.Start();
    }

    /// <summary>Exceptions that mean the remote side went away (reported through <see cref="Closed"/>).</summary>
    protected virtual bool IsConnectionLoss(Exception ex) => ex is ObjectDisposedException or IOException;

    private void ReadLoop(Stream output)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (true)
            {
                var read = output.Read(buffer, 0, buffer.Length);
                if (read == 0) break;

                lock (_gate)
                {
                    while (_pending.Length >= MaxBufferedBytes && !IsDisposed) Monitor.Wait(_gate);
                    if (IsDisposed) return;
                    _pending.Write(buffer, 0, read);
                }

                OutputAvailable?.Invoke();
            }

            if (!IsDisposed) Closed?.Invoke("Oturum sonlandı.");
        }
        catch (Exception ex) when (IsConnectionLoss(ex))
        {
            if (!IsDisposed) Closed?.Invoke($"Bağlantı koptu: {ex.Message}");
        }
    }

    /// <summary>Releases the connection; called once.</summary>
    protected abstract void DisposeConnection();

    public void Dispose()
    {
        lock (_gate)
        {
            if (IsDisposed) return;
            IsDisposed = true;
            Monitor.PulseAll(_gate);
        }
        DisposeConnection();
        _pending.Dispose();
        GC.SuppressFinalize(this);
    }
}
