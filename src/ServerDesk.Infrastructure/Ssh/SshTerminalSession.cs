using System.Net.Sockets;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace ServerDesk.Infrastructure.Ssh;

public sealed record SshTarget(string Host, int Port, string Username);

/// <summary>Secrets for one connection: a password, or a private key with optional passphrase.</summary>
public sealed record SshAuth(string? Password, string? PrivateKey, string? Passphrase);

/// <summary>The key a server presented, in OpenSSH terms.</summary>
public sealed record SshHostKey(string Host, int Port, string Algorithm, string Fingerprint);

/// <summary>Connecting failed; the message is shown to the user.</summary>
public sealed class SshSessionException : Exception
{
    public SshSessionException(string message)
        : base(message)
    {
    }

    public SshSessionException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public SshSessionException()
    {
    }
}

/// <summary>
/// One interactive SSH shell (from spikes/TerminalSpike). Output is buffered off the UI thread and
/// drained with <see cref="TryDrain"/>; the reader blocks while the buffer is full (backpressure).
/// </summary>
public sealed class SshTerminalSession : IDisposable
{
    private const int MaxBufferedBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan HostKeyDecisionTimeout = TimeSpan.FromMinutes(5);

    private readonly SshClient _client;
    private readonly object _gate = new();
    private readonly MemoryStream _pending = new();
    private readonly Func<SshHostKey, Task<bool>> _verifyHostKey;
    private readonly SshTarget _target;
    private ShellStream? _shell;
    private Thread? _reader;
    private bool _hostKeyRejected;
    private bool _disposed;

    /// <param name="verifyHostKey">
    /// Decides whether to trust the server's key. Called on a background thread during the key
    /// exchange, which waits for the answer (the UI may ask the user).
    /// </param>
    public SshTerminalSession(SshTarget target, SshAuth auth, Func<SshHostKey, Task<bool>> verifyHostKey)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(auth);
        ArgumentNullException.ThrowIfNull(verifyHostKey);
        _target = target;
        _verifyHostKey = verifyHostKey;
        _client = new SshClient(new ConnectionInfo(target.Host, target.Port, target.Username, AuthMethods(target.Username, auth)))
        {
            KeepAliveInterval = TimeSpan.FromSeconds(30),
        };
        _client.HostKeyReceived += OnHostKeyReceived;
    }

    public SshHostKey? HostKey { get; private set; }

    /// <summary>Raised on the reader thread when output is buffered.</summary>
    public event Action? OutputAvailable;

    /// <summary>Raised on the reader thread when the remote shell ends or fails.</summary>
    public event Action<string>? Closed;

    private static AuthenticationMethod[] AuthMethods(string user, SshAuth auth)
    {
        if (auth.PrivateKey is { Length: > 0 } key)
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(key.TrimEnd() + "\n"));
            var file = string.IsNullOrEmpty(auth.Passphrase) ? new PrivateKeyFile(stream) : new PrivateKeyFile(stream, auth.Passphrase);
            return [new PrivateKeyAuthenticationMethod(user, file)];
        }

        var password = auth.Password ?? "";
        // Many servers take passwords through keyboard-interactive instead of the password method.
        var interactive = new KeyboardInteractiveAuthenticationMethod(user);
        interactive.AuthenticationPrompt += (_, e) =>
        {
            foreach (var prompt in e.Prompts) prompt.Response = password;
        };
        return [new PasswordAuthenticationMethod(user, password), interactive];
    }

    private void OnHostKeyReceived(object? sender, HostKeyEventArgs e)
    {
        HostKey = new SshHostKey(_target.Host, _target.Port, e.HostKeyName, "SHA256:" + e.FingerPrintSHA256);
        var decision = _verifyHostKey(HostKey);
        e.CanTrust = decision.Wait(HostKeyDecisionTimeout) && decision.Result;
        _hostKeyRejected = !e.CanTrust;
    }

    /// <exception cref="SshSessionException">Unreachable, host key rejected or authentication failed.</exception>
    public async Task ConnectAsync(int columns, int rows, CancellationToken cancellationToken)
    {
        try
        {
            await _client.ConnectAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SshConnectionException ex) when (_hostKeyRejected)
        {
            throw new SshSessionException("Sunucunun host key’ine güvenilmedi; bağlantı kurulmadı.", ex);
        }
        catch (SshAuthenticationException ex)
        {
            throw new SshSessionException($"Kimlik doğrulama başarısız ({_target.Username}@{_target.Host}).", ex);
        }
        catch (SocketException ex)
        {
            throw new SshSessionException($"{_target.Host}:{_target.Port} adresine ulaşılamadı: {ex.Message}", ex);
        }
        catch (Exception ex) when (ex is SshException or TimeoutException or IOException)
        {
            throw new SshSessionException($"SSH bağlantısı kurulamadı: {ex.Message}", ex);
        }

        var modes = new Dictionary<TerminalModes, uint> { [TerminalModes.IUTF8] = 1 };
        _shell = _client.CreateShellStream("xterm-256color", (uint)columns, (uint)rows, 0, 0, 64 * 1024, modes);
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "ssh-reader" };
        _reader.Start();
    }

    public void Write(string data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (_shell is null || _disposed) return;
        var bytes = Encoding.UTF8.GetBytes(data);
        _shell.Write(bytes, 0, bytes.Length);
        _shell.Flush();
    }

    public void Resize(int columns, int rows)
    {
        if (!_disposed) _shell?.ChangeWindowSize((uint)columns, (uint)rows, 0, 0);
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
        _client.HostKeyReceived -= OnHostKeyReceived;
        _client.Dispose();
        _pending.Dispose();
    }
}
