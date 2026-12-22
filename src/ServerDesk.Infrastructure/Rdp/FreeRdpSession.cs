using System.Runtime.InteropServices;
using System.Text;

namespace ServerDesk.Infrastructure.Rdp;

/// <summary>A server certificate presented during the RDP TLS handshake.</summary>
public sealed record RdpCertificate(string Host, int Port, string Fingerprint, string Subject);

/// <summary>
/// RDP via FreeRDP 3 through the native/sdfreerdp.c shim (software GDI, BGRA32). The certificate is
/// trusted only if <see cref="FreeRdpSession(Func{RdpCertificate, Task{bool}})"/>'s callback says so.
/// </summary>
public sealed unsafe partial class FreeRdpSession : IRdpSession
{
    private const string Lib = "sdfreerdp";

    private readonly GCHandle _self;
    private IntPtr _session;
    private int _disconnectRaised;

    // Files copied on the server land here; removed when the session ends.
    private readonly string _downloadDir = Path.Combine(DownloadRoot, Guid.NewGuid().ToString("N"));

    private static readonly TimeSpan CertificateDecisionTimeout = TimeSpan.FromMinutes(5);

    private readonly Func<RdpCertificate, Task<bool>> _verifyCertificate;

    /// <param name="verifyCertificate">
    /// Decides whether to trust the server certificate. Called on the connecting thread, which waits
    /// for the answer (the UI may ask the user).
    /// </param>
    public FreeRdpSession(Func<RdpCertificate, Task<bool>> verifyCertificate)
    {
        ArgumentNullException.ThrowIfNull(verifyCertificate);
        _verifyCertificate = verifyCertificate;
        _self = GCHandle.Alloc(this);
        _session = sd_create(GCHandle.ToIntPtr(_self), &OnFrame, &OnResize, &OnDisconnect, &OnClipboard,
            &OnFiles, &OnProgress, &OnVerify);
        if (_session == IntPtr.Zero) throw new InvalidOperationException("sd_create failed");

        Directory.CreateDirectory(_downloadDir);
        sd_set_download_dir(_session, _downloadDir);
    }

    /// <summary>
    /// Whether the MD4 and RC4 that NTLM needs work with the loaded FreeRDP and OpenSSL (the legacy
    /// provider must be found). For package checks; does not connect anywhere.
    /// </summary>
    public static bool SelfTest() => sd_selftest() == 1;

    public string Name => "FreeRDP";

    public RdpPixelFormat PixelFormat => RdpPixelFormat.Bgra8888;

    public bool SupportsClipboard => true;

    public string Fingerprint => _session == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(sd_get_fingerprint(_session)) ?? "";

    public event Action<int, int, int, int>? FrameUpdated;
    public event Action<int, int>? DesktopResized;
    public event Action<string>? Disconnected;
    public event Action<string>? RemoteClipboardText;
    public event Action<IReadOnlyList<string>>? RemoteClipboardFiles;
    public event Action<long, long>? ClipboardProgress;
    public event Action<string>? ClipboardError;

    public Task<(int Width, int Height)> ConnectAsync(RdpConnectOptions options, CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            var error = new byte[512];
            int rc;
            fixed (byte* errorPtr = error)
            {
                rc = sd_connect(_session, options.Host, options.Port, options.User, options.Domain,
                    options.Password, options.Width, options.Height, errorPtr, error.Length);
            }
            if (rc != 0)
                throw new InvalidOperationException(Encoding.UTF8.GetString(error).TrimEnd('\0'));

            sd_get_size(_session, out var width, out var height);
            return (width, height);
        }, cancellationToken);

    // Called on the UI thread, like Dispose. The clipboard poll and queued frames can still arrive after
    // the session was closed; the shim must not see its freed (null) handle.

    public void CopyRegion(int x, int y, int width, int height, IntPtr destination, int destinationStride)
    {
        if (_session != IntPtr.Zero) sd_copy_region(_session, x, y, width, height, (byte*)destination, destinationStride);
    }

    public void SendKey(ushort scancode, bool extended, bool down)
    {
        if (_session != IntPtr.Zero) sd_send_key(_session, scancode, extended ? 1 : 0, down ? 1 : 0);
    }

    public void SendMouseMove(int x, int y)
    {
        if (_session != IntPtr.Zero) sd_mouse_move(_session, x, y);
    }

    public void SendMouseButton(RdpMouseButton button, bool down, int x, int y)
    {
        if (_session == IntPtr.Zero) return;
        sd_mouse_move(_session, x, y);
        sd_mouse_button(_session, (int)button, down ? 1 : 0, x, y);
    }

    public void SendWheel(int delta, bool horizontal, int x, int y)
    {
        if (_session != IntPtr.Zero) sd_mouse_wheel(_session, delta, horizontal ? 1 : 0, x, y);
    }

    public void SetLocalClipboardText(string text)
    {
        if (_session != IntPtr.Zero) sd_set_clipboard_text(_session, text);
    }

    public void SetLocalClipboardFiles(IReadOnlyList<string> paths)
    {
        if (_session == IntPtr.Zero) return;
        // RFC 2483 URI list; Uri escapes spaces and non-ASCII names.
        var uriList = string.Concat(paths.Select(p => new Uri(p).AbsoluteUri + "\r\n"));
        sd_set_clipboard_files(_session, uriList);
    }

    /// <summary>
    /// Closes the session off the caller's thread: a server that stopped answering can hold the
    /// disconnect for seconds, which would freeze the window.
    /// </summary>
    public void Dispose()
    {
        var session = _session;
        if (session == IntPtr.Zero) return;
        _session = IntPtr.Zero;
        _ = Task.Run(() =>
        {
            // Still busy after the wait: leak the session rather than free memory its thread is using.
            if (sd_disconnect(session) == 0) return;
            sd_free(session);
            _self.Free();
            DeleteDirectory(_downloadDir);
        });
    }

    private static string DownloadRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ServerDesk", "rdp-clipboard");

    /// <summary>Removes files copied from servers that an earlier run left behind (crash, forced quit). Call at start-up only.</summary>
    public static void DeleteLeftoverDownloads() => DeleteDirectory(DownloadRoot);

    private static void DeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // In use or not ours; the next start tries again.
        }
    }

    // --- Native callbacks (FreeRDP threads) ------------------------------------------------------

    private static FreeRdpSession? From(IntPtr user) =>
        user == IntPtr.Zero ? null : GCHandle.FromIntPtr(user).Target as FreeRdpSession;

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static void OnFrame(IntPtr user, int x, int y, int w, int h) => From(user)?.FrameUpdated?.Invoke(x, y, w, h);

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static void OnResize(IntPtr user, int w, int h) => From(user)?.DesktopResized?.Invoke(w, h);

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static void OnDisconnect(IntPtr user, byte* reason)
    {
        var engine = From(user);
        if (engine is null || Interlocked.Exchange(ref engine._disconnectRaised, 1) == 1) return;
        engine.Disconnected?.Invoke(Marshal.PtrToStringUTF8((IntPtr)reason) ?? "Oturum kapandı");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static void OnClipboard(IntPtr user, byte* utf8) =>
        From(user)?.RemoteClipboardText?.Invoke(Marshal.PtrToStringUTF8((IntPtr)utf8) ?? "");

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static void OnFiles(IntPtr user, byte* paths, byte* error)
    {
        var engine = From(user);
        if (engine is null) return;
        if (paths is null)
        {
            engine.ClipboardError?.Invoke(Marshal.PtrToStringUTF8((IntPtr)error) ?? "Dosya aktarımı başarısız");
            return;
        }
        var list = (Marshal.PtrToStringUTF8((IntPtr)paths) ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        engine.RemoteClipboardFiles?.Invoke(list);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int OnVerify(IntPtr user, byte* host, int port, byte* fingerprint, byte* subject)
    {
        if (From(user) is not { } session) return 0;
        var certificate = new RdpCertificate(
            Marshal.PtrToStringUTF8((IntPtr)host) ?? "", port,
            Marshal.PtrToStringUTF8((IntPtr)fingerprint) ?? "", Marshal.PtrToStringUTF8((IntPtr)subject) ?? "");
        try
        {
            var decision = session._verifyCertificate(certificate);
            return decision.Wait(CertificateDecisionTimeout) && decision.Result ? 1 : 0;
        }
        catch (AggregateException)
        {
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static void OnProgress(IntPtr user, ulong done, ulong total) =>
        From(user)?.ClipboardProgress?.Invoke((long)done, (long)total);

    // --- P/Invoke --------------------------------------------------------------------------------

    [LibraryImport(Lib)]
    private static partial IntPtr sd_create(IntPtr user,
        delegate* unmanaged[Cdecl]<IntPtr, int, int, int, int, void> onFrame,
        delegate* unmanaged[Cdecl]<IntPtr, int, int, void> onResize,
        delegate* unmanaged[Cdecl]<IntPtr, byte*, void> onDisconnect,
        delegate* unmanaged[Cdecl]<IntPtr, byte*, void> onClipboard,
        delegate* unmanaged[Cdecl]<IntPtr, byte*, byte*, void> onFiles,
        delegate* unmanaged[Cdecl]<IntPtr, ulong, ulong, void> onProgress,
        delegate* unmanaged[Cdecl]<IntPtr, byte*, int, byte*, byte*, int> onVerify);

    [LibraryImport(Lib)]
    private static partial int sd_selftest();

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int sd_connect(IntPtr session, string host, int port, string user, string? domain,
        string password, int width, int height, byte* error, int errorLength);

    [LibraryImport(Lib)]
    private static partial void sd_get_size(IntPtr session, out int width, out int height);

    [LibraryImport(Lib)]
    private static partial IntPtr sd_get_fingerprint(IntPtr session);

    [LibraryImport(Lib)]
    private static partial void sd_copy_region(IntPtr session, int x, int y, int w, int h, byte* dest, int destStride);

    [LibraryImport(Lib)]
    private static partial void sd_send_key(IntPtr session, int scancode, int extended, int down);

    [LibraryImport(Lib)]
    private static partial void sd_mouse_move(IntPtr session, int x, int y);

    [LibraryImport(Lib)]
    private static partial void sd_mouse_button(IntPtr session, int button, int down, int x, int y);

    [LibraryImport(Lib)]
    private static partial void sd_mouse_wheel(IntPtr session, int delta, int horizontal, int x, int y);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    private static partial void sd_set_clipboard_text(IntPtr session, string utf8);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    private static partial void sd_set_clipboard_files(IntPtr session, string uriList);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    private static partial void sd_set_download_dir(IntPtr session, string dir);

    [LibraryImport(Lib)]
    private static partial int sd_disconnect(IntPtr session);

    [LibraryImport(Lib)]
    private static partial void sd_free(IntPtr session);
}
