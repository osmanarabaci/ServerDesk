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
/// An authenticated SSH connection shared by terminals and the Command Center: builds the auth
/// methods, checks the host key through a callback and turns failures into Turkish messages.
/// </summary>
public sealed class SshConnection : IDisposable
{
    private static readonly TimeSpan HostKeyDecisionTimeout = TimeSpan.FromMinutes(5);

    private readonly Func<SshHostKey, Task<bool>> _verifyHostKey;
    private readonly SshTarget _target;
    private bool _hostKeyRejected;

    /// <param name="verifyHostKey">
    /// Decides whether to trust the server's key. Called on a background thread during the key
    /// exchange, which waits for the answer (the UI may ask the user).
    /// </param>
    /// <exception cref="SshSessionException">The private key cannot be read.</exception>
    public SshConnection(SshTarget target, SshAuth auth, Func<SshHostKey, Task<bool>> verifyHostKey)
        : this(target, auth, verifyHostKey, info => new SshClient(info))
    {
    }

    private SshConnection(SshTarget target, SshAuth auth, Func<SshHostKey, Task<bool>> verifyHostKey, Func<ConnectionInfo, BaseClient> create)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(auth);
        ArgumentNullException.ThrowIfNull(verifyHostKey);
        _target = target;
        _verifyHostKey = verifyHostKey;
        Base = create(new ConnectionInfo(target.Host, target.Port, target.Username, AuthMethods(target.Username, auth)));
        Base.KeepAliveInterval = TimeSpan.FromSeconds(30);
        Base.HostKeyReceived += OnHostKeyReceived;
    }

    /// <summary>A connection for file transfer; use <see cref="Sftp"/>.</summary>
    public static SshConnection ForSftp(SshTarget target, SshAuth auth, Func<SshHostKey, Task<bool>> verifyHostKey) =>
        new(target, auth, verifyHostKey, info => new SftpClient(info));

    private BaseClient Base { get; }

    /// <summary>The shell/exec client (connections made with the public constructor).</summary>
    public SshClient Client => (SshClient)Base;

    /// <summary>The SFTP client (connections made with <see cref="ForSftp"/>).</summary>
    public SftpClient Sftp => (SftpClient)Base;

    public SshTarget Target => _target;

    public SshHostKey? HostKey { get; private set; }

    private static AuthenticationMethod[] AuthMethods(string user, SshAuth auth)
    {
        if (auth.PrivateKey is { Length: > 0 } key)
        {
            try
            {
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes(key.TrimEnd() + "\n"));
                var file = string.IsNullOrEmpty(auth.Passphrase) ? new PrivateKeyFile(stream) : new PrivateKeyFile(stream, auth.Passphrase);
                return [new PrivateKeyAuthenticationMethod(user, file)];
            }
            catch (Exception ex) when (ex is SshException or FormatException or ArgumentException or InvalidOperationException
                                           or NotSupportedException or System.Security.Cryptography.CryptographicException)
            {
                throw new SshSessionException($"Özel anahtar okunamadı: {ex.Message}", ex);
            }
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
        try
        {
            var decision = _verifyHostKey(HostKey);
            e.CanTrust = decision.Wait(HostKeyDecisionTimeout) && decision.Result;
        }
        catch (AggregateException)
        {
            e.CanTrust = false; // no answer (e.g. the app is closing) is not a yes
        }
        _hostKeyRejected = !e.CanTrust;
    }

    /// <exception cref="SshSessionException">Unreachable, host key rejected or authentication failed.</exception>
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Base.ConnectAsync(cancellationToken).ConfigureAwait(false);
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
        catch (ObjectDisposedException ex)
        {
            throw new SshSessionException("Bağlantı kurulurken kapatıldı.", ex);
        }
        catch (Exception ex) when (ex is SshException or TimeoutException or IOException)
        {
            throw new SshSessionException($"SSH bağlantısı kurulamadı: {ex.Message}", ex);
        }
    }

    public void Dispose()
    {
        Base.HostKeyReceived -= OnHostKeyReceived;
        Base.Dispose();
    }
}
