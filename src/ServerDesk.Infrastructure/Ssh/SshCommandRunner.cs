using System.Text;
using Renci.SshNet.Common;

namespace ServerDesk.Infrastructure.Ssh;

/// <summary>How a Command Center run ended. <see cref="ExitCode"/> is null when the server sent none (e.g. killed by a signal).</summary>
public sealed record SshCommandResult(int? ExitCode, string? ExitSignal, bool Cancelled);

/// <summary>
/// Runs one command over its own SSH exec channel (not a terminal): stdout and stderr stream to
/// <c>onOutput</c> as they arrive, and the exit code is returned. No pseudo-terminal is allocated,
/// so interactive programs (sudo with a password prompt, top) do not work here.
/// </summary>
public static class SshCommandRunner
{
    /// <param name="onOutput">Called on a background thread with decoded text; <c>true</c> marks stderr.</param>
    /// <exception cref="SshSessionException">Connecting or running failed.</exception>
    public static async Task<SshCommandResult> RunAsync(SshTarget target, SshAuth auth, Func<SshHostKey, Task<bool>> verifyHostKey,
        string command, Action<string, bool> onOutput, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        ArgumentNullException.ThrowIfNull(onOutput);
        using var connection = new SshConnection(target, auth, verifyHostKey);
        await connection.ConnectAsync(cancellationToken).ConfigureAwait(false);

        using var ssh = connection.Client.CreateCommand(command);
        var running = ssh.ExecuteAsync(cancellationToken);
        var stdout = PumpAsync(ssh.OutputStream, text => onOutput(text, false));
        var stderr = PumpAsync(ssh.ExtendedOutputStream, text => onOutput(text, true));
        try
        {
            await running.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            return new SshCommandResult(null, ssh.ExitSignal, Cancelled: true);
        }
        catch (Exception ex) when (ex is SshException or IOException)
        {
            throw new SshSessionException($"Komut çalıştırılamadı: {ex.Message}", ex);
        }

        await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
        return new SshCommandResult(ssh.ExitStatus, ssh.ExitSignal, Cancelled: false);
    }

    /// <summary>Reads until the channel closes; the decoder keeps multi-byte characters split across reads intact.</summary>
    private static async Task PumpAsync(Stream stream, Action<string> onText)
    {
        var decoder = Encoding.UTF8.GetDecoder();
        var bytes = new byte[16 * 1024];
        var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
        try
        {
            int read;
            while ((read = await stream.ReadAsync(bytes).ConfigureAwait(false)) > 0)
            {
                var count = decoder.GetChars(bytes, 0, read, chars, 0, flush: false);
                if (count > 0) onText(new string(chars, 0, count));
            }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or IOException or SshException)
        {
            // The channel went away (cancel or disconnect); the caller reports why.
        }
    }
}
