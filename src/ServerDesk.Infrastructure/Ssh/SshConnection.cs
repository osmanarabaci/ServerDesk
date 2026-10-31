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
    public SshConnection(SshTarget target, SshAuth auth, Func<SshHostKey, Task<bool>> verifyHostKey)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(auth);
        ArgumentNullException.ThrowIfNull(verifyHostKey);
        _target = target;
        _verifyHostKey = verifyHostKey;
        Client = new SshClient(new ConnectionInfo(target.Host, target.Port, target.Username, AuthMethods(target.Username, auth)))
        {
            KeepAliveInterval = TimeSpan.FromSeconds(30),
        };
        Client.HostKeyReceived += OnHostKeyReceived;
    }

    public SshClient Client { get; }

    public SshTarget Target => _target;

    public SshHostKey? HostKey { get; private set; }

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
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Client.ConnectAsync(cancellationToken).ConfigureAwait(false);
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
    }

    public void Dispose()
    {
        Client.HostKeyReceived -= OnHostKeyReceived;
        Client.Dispose();
    }
}
