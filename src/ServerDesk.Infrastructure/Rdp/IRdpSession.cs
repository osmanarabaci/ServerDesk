namespace ServerDesk.Infrastructure.Rdp;

public sealed record RdpConnectOptions(
    string Host, int Port, string User, string Password, string? Domain, int Width, int Height);

public enum RdpPixelFormat { Rgba8888, Bgra8888 }

public enum RdpMouseButton { Left, Right, Middle, X1, X2 }

/// <summary>
/// One RDP session. The engine owns the remote desktop image; the view copies dirty regions out of it.
/// Events are raised on engine threads.
/// </summary>
public interface IRdpSession : IDisposable
{
    string Name { get; }

    RdpPixelFormat PixelFormat { get; }

    /// <summary>A region (x, y, width, height) of the desktop image changed.</summary>
    event Action<int, int, int, int>? FrameUpdated;

    /// <summary>The server changed the desktop size; the whole image must be copied again.</summary>
    event Action<int, int>? DesktopResized;

    event Action<string>? Disconnected;

    /// <summary>Connects and returns the desktop size the server accepted.</summary>
    Task<(int Width, int Height)> ConnectAsync(RdpConnectOptions options, CancellationToken cancellationToken);

    /// <summary>
    /// Copies a region of the desktop image into <paramref name="destination"/>, a buffer laid out
    /// like the full desktop with <paramref name="destinationStride"/> bytes per row.
    /// </summary>
    void CopyRegion(int x, int y, int width, int height, IntPtr destination, int destinationStride);

    void SendKey(ushort scancode, bool extended, bool down);

    void SendMouseMove(int x, int y);

    void SendMouseButton(RdpMouseButton button, bool down, int x, int y);

    /// <summary>Delta in wheel units (120 per notch).</summary>
    void SendWheel(int delta, bool horizontal, int x, int y);

    /// <summary>Whether text clipboard redirection works on this platform.</summary>
    bool SupportsClipboard { get; }

    /// <summary>Text copied on the remote desktop.</summary>
    event Action<string>? RemoteClipboardText;

    /// <summary>Offers local clipboard text to the remote desktop.</summary>
    void SetLocalClipboardText(string text);

    /// <summary>Files copied on the remote desktop, downloaded to local paths (top-level items).</summary>
    event Action<IReadOnlyList<string>>? RemoteClipboardFiles;

    /// <summary>Bytes downloaded and total bytes of the current remote file copy.</summary>
    event Action<long, long>? ClipboardProgress;

    event Action<string>? ClipboardError;

    /// <summary>Offers local files and folders to the remote desktop.</summary>
    void SetLocalClipboardFiles(IReadOnlyList<string> paths);
}
