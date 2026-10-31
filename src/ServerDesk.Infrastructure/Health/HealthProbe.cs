using System.Net.Sockets;
using Renci.SshNet.Common;
using ServerDesk.Core.Health;
using ServerDesk.Infrastructure.Ssh;

namespace ServerDesk.Infrastructure.Health;

/// <summary>The server answered over SSH but its output was not understood (unsupported OS or shell).</summary>
public sealed class HealthProbeException : Exception
{
    public HealthProbeException(string message)
        : base(message)
    {
    }

    public HealthProbeException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public HealthProbeException()
    {
    }
}

/// <summary>Agentless checks: metrics over an SSH exec channel, reachability over TCP.</summary>
public static class HealthProbe
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Runs the Linux script (or the Windows one first when <paramref name="windowsFirst"/>) and
    /// falls back to the other platform when the output is not recognised.
    /// </summary>
    /// <exception cref="SshSessionException">Connecting failed (including an untrusted host key).</exception>
    /// <exception cref="HealthProbeException">Neither script produced usable output.</exception>
    /// <exception cref="TimeoutException">The check took longer than <see cref="Timeout"/>.</exception>
    public static async Task<HealthReading> MeasureAsync(SshTarget target, SshAuth auth, Func<SshHostKey, Task<bool>> verifyHostKey,
        bool windowsFirst, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        try
        {
            using var connection = new SshConnection(target, auth, verifyHostKey);
            await connection.ConnectAsync(timeout.Token).ConfigureAwait(false);

            (string Script, Func<string, HealthReading?> Parse)[] attempts = windowsFirst
                ? [(HealthScripts.Windows, HealthScripts.ParseWindows), (HealthScripts.Linux, HealthScripts.ParseLinux)]
                : [(HealthScripts.Linux, HealthScripts.ParseLinux), (HealthScripts.Windows, HealthScripts.ParseWindows)];
            foreach (var (script, parse) in attempts)
            {
                using var command = connection.Client.CreateCommand(script);
                await command.ExecuteAsync(timeout.Token).ConfigureAwait(false);
                if (parse(command.Result) is { } reading) return reading;
            }
            throw new HealthProbeException("Sunucunun çıktısı tanınmadı (Linux /proc ya da Windows PowerShell gerekli).");
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Sağlık kontrolü {Timeout.TotalSeconds:0} saniyede tamamlanmadı.");
        }
        catch (Exception ex) when (ex is SshException or IOException)
        {
            throw new HealthProbeException($"Sağlık komutu çalıştırılamadı: {ex.Message}", ex);
        }
    }

    /// <summary>WinRM's HTTP port; HTTPS (5986) is rarely configured.</summary>
    public const int WinRmPort = 5985;

    /// <summary>First use on a server prepares PowerShell modules, which takes several seconds.</summary>
    public static readonly TimeSpan WinRmTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Runs the Windows health script over NTLM-encrypted WinRM (HTTP 5985).</summary>
    /// <exception cref="WinRmException">Refused or failed.</exception>
    /// <exception cref="HealthProbeException">The output was not understood.</exception>
    /// <exception cref="TimeoutException">The check took longer than <see cref="WinRmTimeout"/>.</exception>
    public static async Task<HealthReading> MeasureWinRmAsync(string host, string user, string password, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(WinRmTimeout);
        try
        {
            using var client = new WinRmClient(host, WinRmPort, WinRmClient.Credential(user, password));
            var (_, stdout, _) = await client.RunAsync("powershell", HealthScripts.WindowsArguments, timeout.Token).ConfigureAwait(false);
            return HealthScripts.ParseWindows(stdout) ?? throw new HealthProbeException("WinRM çalıştı ama PowerShell çıktısı tanınmadı.");
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"WinRM sağlık kontrolü {WinRmTimeout.TotalSeconds:0} saniyede tamamlanmadı.");
        }
    }

    /// <summary>Whether a TCP connection to the port succeeds within <paramref name="timeout"/>.</summary>
    public static async Task<bool> PortOpenAsync(string host, int port, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var client = new TcpClient();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            await client.ConnectAsync(host, port, limit.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (SocketException)
        {
            return false;
        }
    }
}
