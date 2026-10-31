using ServerDesk.Core.Commands;
using ServerDesk.Core.Inventory;
using ServerDesk.Infrastructure.Ssh;

namespace ServerDesk.App.ViewModels;

/// <summary>Credentials for one SSH run, resolved from the vault or asked once.</summary>
public sealed record SshLogin(SshTarget Target, SshAuth Auth);

public sealed record PasswordLogin(string User, string Password);

/// <summary>What pages that work over SSH (Command Center, SFTP) need from the shell.</summary>
public interface ISshHost
{
    /// <summary>Credentials for the endpoint; null when the user cancels the prompt.</summary>
    Task<SshLogin?> ResolveSshLoginAsync(Server server, ServerEndpoint endpoint);

    /// <summary>User name and password for a database endpoint (asked once when the profile lacks them); null when cancelled.</summary>
    Task<PasswordLogin?> ResolvePasswordLoginAsync(Server server, ServerEndpoint endpoint);

    /// <summary>
    /// A TLS certificate the system does not trust (databases): known fingerprints pass, unknown or
    /// changed ones ask the user, like SSH host keys (callable from any thread).
    /// </summary>
    Task<bool> VerifyCertificateAsync(string host, int port, string fingerprint, string subject);

    /// <summary>Host key check against the vault; may ask the user (callable from any thread).</summary>
    Task<bool> VerifyHostKeyAsync(SshHostKey key);

    /// <summary>Production confirmation for a critical command.</summary>
    Task<bool> ConfirmCriticalAsync(string serverName, string command, CriticalMatch match, bool isInteractive);

    /// <summary>Shows a ready-made terminal tab (Kubernetes exec) with the usual input guard.</summary>
    void OpenSession(TerminalSessionViewModel session);

    /// <summary>Opens an SSH terminal tab that runs <paramref name="command"/> instead of the login shell.</summary>
    Task OpenTerminalAsync(Server server, ServerEndpoint endpoint, string command, string title);

    /// <summary>Shows a prompt over everything and waits for its answer (Esc cancels it).</summary>
    Task<T> PromptAsync<T>(IPrompt<T> prompt);

    /// <summary>Shows a page sheet; null closes it.</summary>
    void ShowCommandSheet(object? sheet);

    void ShowToast(string message);
}
