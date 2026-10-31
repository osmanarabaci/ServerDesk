using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;
using ServerDesk.Infrastructure.Terminal;

namespace ServerDesk.Infrastructure.Ssh;

/// <summary>One interactive SSH shell (from spikes/TerminalSpike).</summary>
public sealed class SshTerminalSession : TerminalBackend
{
    private readonly SshConnection _connection;
    private ShellStream? _shell;

    /// <param name="verifyHostKey">See <see cref="SshConnection"/>.</param>
    public SshTerminalSession(SshTarget target, SshAuth auth, Func<SshHostKey, Task<bool>> verifyHostKey) =>
        _connection = new SshConnection(target, auth, verifyHostKey);

    public SshHostKey? HostKey => _connection.HostKey;

    public override string Description => HostKey?.Algorithm ?? "ssh";

    /// <exception cref="SshSessionException">Unreachable, host key rejected or authentication failed.</exception>
    public override async Task ConnectAsync(int columns, int rows, CancellationToken cancellationToken)
    {
        await _connection.ConnectAsync(cancellationToken).ConfigureAwait(false);

        var modes = new Dictionary<TerminalModes, uint> { [TerminalModes.IUTF8] = 1 };
        _shell = _connection.Client.CreateShellStream("xterm-256color", (uint)columns, (uint)rows, 0, 0, 64 * 1024, modes);
        StartReading(_shell, "ssh-reader");
    }

    /// <remarks>
    /// When the remote side ends the shell, SSH.NET disposes the stream before Closed reaches the
    /// UI; input and resizes in that window are dropped instead of throwing.
    /// </remarks>
    public override void Write(string data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (_shell is null || IsDisposed) return;
        var bytes = Encoding.UTF8.GetBytes(data);
        try
        {
            _shell.Write(bytes, 0, bytes.Length);
            _shell.Flush();
        }
        catch (Exception ex) when (IsConnectionLoss(ex))
        {
            // The shell has ended; Closed reports it.
        }
    }

    public override void Resize(int columns, int rows)
    {
        if (IsDisposed || _shell is null) return;
        try
        {
            _shell.ChangeWindowSize((uint)columns, (uint)rows, 0, 0);
        }
        catch (Exception ex) when (IsConnectionLoss(ex))
        {
            // The shell has ended; Closed reports it.
        }
    }

    protected override bool IsConnectionLoss(Exception ex) => ex is SshException || base.IsConnectionLoss(ex);

    protected override void DisposeConnection()
    {
        _shell?.Dispose();
        _connection.Dispose();
    }
}
