using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using k8s;
using ServerDesk.Infrastructure.Terminal;

namespace ServerDesk.Infrastructure.Containers;

/// <summary>
/// An interactive TTY in a pod container over the Kubernetes exec WebSocket, for a terminal tab.
/// With a TTY, stdout and stderr arrive on one channel; window size goes on the resize channel.
/// </summary>
public sealed class KubeExecSession : TerminalBackend
{
    private readonly KubeCluster _cluster;
    private readonly string _namespace;
    private readonly string _pod;
    private readonly string? _container;
    private WebSocket? _socket;
    private StreamDemuxer? _demux;
    private Stream? _stdin;
    private Stream? _resize;

    public KubeExecSession(KubeCluster cluster, string ns, string pod, string? container)
    {
        ArgumentNullException.ThrowIfNull(cluster);
        _cluster = cluster;
        _namespace = ns;
        _pod = pod;
        _container = container;
    }

    public override string Description => "exec · " + _cluster.Context.Name;

    /// <exception cref="KubeException">The pod refused the exec (not running, no shell, no rights).</exception>
    public override async Task ConnectAsync(int columns, int rows, CancellationToken cancellationToken)
    {
        _socket = await _cluster.ExecAsync(_namespace, _pod, _container, cancellationToken).ConfigureAwait(false);
        _demux = new StreamDemuxer(_socket, StreamType.RemoteCommand);
        _demux.Start();
        _stdin = _demux.GetStream(null, ChannelIndex.StdIn);
        _resize = _demux.GetStream(null, ChannelIndex.Resize);
        Resize(columns, rows);
        StartReading(_demux.GetStream(ChannelIndex.StdOut, null), "kube-exec-reader");
    }

    public override void Write(string data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (_stdin is null || IsDisposed) return;
        var bytes = Encoding.UTF8.GetBytes(data);
        try
        {
            _stdin.Write(bytes, 0, bytes.Length);
        }
        catch (Exception ex) when (IsConnectionLoss(ex))
        {
            // The exec has ended; Closed reports it.
        }
    }

    public override void Resize(int columns, int rows)
    {
        if (_resize is null || IsDisposed) return;
        var json = Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $$"""{"Width":{{columns}},"Height":{{rows}}}"""));
        try
        {
            _resize.Write(json, 0, json.Length);
        }
        catch (Exception ex) when (IsConnectionLoss(ex))
        {
            // The exec has ended; Closed reports it.
        }
    }

    protected override bool IsConnectionLoss(Exception ex) => ex is WebSocketException || base.IsConnectionLoss(ex);

    protected override void DisposeConnection()
    {
        _demux?.Dispose();
        _socket?.Dispose();
    }
}
