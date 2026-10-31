using Devolutions.IronRdp;

namespace RdpSpike;

/// <summary>
/// RDP via Devolutions IronRDP (Rust, .NET bindings). Follows the upstream AvaloniaExample flow:
/// Connection.Connect → ActiveStage.Process loop → DecodedImage (RGBA).
/// </summary>
internal sealed class IronRdpEngine : IRdpEngine
{
    private const int BytesPerPixel = 4;

    private readonly object _stageLock = new();
    private readonly InputDatabase _input = InputDatabase.New();
    private readonly CancellationTokenSource _cts = new();
    private Framed<Stream>? _framed;
    private ActiveStage? _stage;
    private DecodedImage? _image;
    private bool _pointerSoftwareRendering;

    // Copy of the decoded image the view reads from, so CopyRegion never waits on PDU processing.
    private readonly object _mirrorLock = new();
    private byte[] _mirror = [];
    private int _width;
    private int _height;

    public string Name => "IronRDP";

    public RdpPixelFormat PixelFormat => RdpPixelFormat.Rgba8888;

    public event Action<int, int, int, int>? FrameUpdated;
    public event Action<int, int>? DesktopResized;
    public event Action<string>? Disconnected;

    // The .NET bindings only ship a Windows clipboard backend (WinCliprdr); there is no macOS one.
    public bool SupportsClipboard => false;

    public event Action<string>? RemoteClipboardText { add { } remove { } }

    public void SetLocalClipboardText(string text)
    {
    }

    public event Action<IReadOnlyList<string>>? RemoteClipboardFiles { add { } remove { } }
    public event Action<long, long>? ClipboardProgress { add { } remove { } }
    public event Action<string>? ClipboardError { add { } remove { } }

    public void SetLocalClipboardFiles(IReadOnlyList<string> paths)
    {
    }

    public async Task<(int Width, int Height)> ConnectAsync(RdpConnectOptions options, CancellationToken cancellationToken)
    {
        var builder = ConfigBuilder.New();
        builder.WithUsernameAndPassword(options.User, options.Password);
        if (!string.IsNullOrWhiteSpace(options.Domain)) builder.Domain = options.Domain;
        builder.SetDesktopSize((ushort)options.Height, (ushort)options.Width);
        builder.ClientName = "ServerDesk";
        builder.ClientDir = "C:\\";
        builder.PerformanceFlags = PerformanceFlags.NewDefault();
        var config = builder.Build();

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);

        // Spike only: upstream Connection.Connect accepts any server certificate.
        var (result, framedSsl) = await Connection.Connect(config, options.Host, null, options.Port, linked.Token);
        _framed = new Framed<Stream>(framedSsl.GetInner().Item1);

        // ActiveStage.New consumes the result: read everything needed from it first.
        int width = result.DesktopSize.Width, height = result.DesktopSize.Height;
        lock (_stageLock)
        {
            _image = DecodedImage.New(Devolutions.IronRdp.PixelFormat.RgbA32, (ushort)width, (ushort)height);
            _pointerSoftwareRendering = result.PointerSoftwareRendering;
            _stage = ActiveStage.New(result);
        }

        ResetMirror(width, height);
        _ = Task.Run(ReadLoopAsync, CancellationToken.None);
        return (_width, _height);
    }

    private void ResetMirror(int width, int height)
    {
        lock (_mirrorLock)
        {
            _width = width;
            _height = height;
            _mirror = new byte[width * height * BytesPerPixel];
        }
    }

    private async Task ReadLoopAsync()
    {
        var reason = "Oturum kapandı";
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var (action, payload) = await _framed!.ReadPdu(_cts.Token);
                ActiveStageOutputIterator outputs;
                lock (_stageLock) outputs = _stage!.Process(_image!, action, payload);
                if (!await HandleOutputsAsync(outputs)) break;
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            reason = "Bağlantı kesildi";
        }
        catch (Exception ex)
        {
            reason = $"Hata: {ex.Message}";
        }

        Disconnected?.Invoke(reason);
    }

    /// <summary>Returns false when the server ended the session.</summary>
    private async Task<bool> HandleOutputsAsync(ActiveStageOutputIterator outputs)
    {
        using (outputs)
        {
            while (!outputs.IsEmpty())
            {
                using var output = outputs.Next()!;
                switch (output.EnumType)
                {
                    case ActiveStageOutputType.Terminate:
                        return false;

                    case ActiveStageOutputType.ResponseFrame:
                        await WriteAsync(output.ResponseFrame);
                        break;

                    case ActiveStageOutputType.GraphicsUpdate:
                        CopyDamageToMirror(output.GraphicsUpdate);
                        break;

                    case ActiveStageOutputType.DeactivateAll:
                        await ReactivateAsync();
                        break;
                }
            }
        }
        return true;
    }

    private void CopyDamageToMirror(InclusiveRectangle damage)
    {
        int x, y, w, h;
        lock (_stageLock)
        lock (_mirrorLock)
        {
            if (_image is null || _image.Width != _width || _image.Height != _height) return;
            _image.CopyRectInto(damage, _mirror, (nuint)(_width * BytesPerPixel));
            (x, y, w, h) = (damage.Left, damage.Top, damage.Right - damage.Left + 1, damage.Bottom - damage.Top + 1);
        }
        FrameUpdated?.Invoke(x, y, w, h);
    }

    private async Task ReactivateAsync()
    {
        ConnectionActivationSequence sequence;
        lock (_stageLock) sequence = _stage!.CreateConnectionActivation();

        var buffer = WriteBuf.New();
        while (sequence.State.Type != ConnectionActivationStateType.Finalized)
        {
            await Connection.SingleSequenceStep(sequence, buffer, _framed!, _cts.Token);
        }

        var finalized = sequence.State.Finalized;
        var size = finalized.DesktopSize;
        lock (_stageLock)
        {
            var previous = _image;
            _image = DecodedImage.New(Devolutions.IronRdp.PixelFormat.RgbA32, size.Width, size.Height);
            previous?.Dispose();
            _stage!.Reactivate(sequence.IoChannelId, sequence.UserChannelId, finalized.ShareId,
                finalized.EnableServerPointer, finalized.PointerSoftwareRendering,
                finalized.StaticChannelChunkSize, finalized.WindowSupportLevel);
            _stage.EnableServerPointer = finalized.EnableServerPointer;
            _pointerSoftwareRendering = finalized.PointerSoftwareRendering;
        }

        ResetMirror(size.Width, size.Height);
        DesktopResized?.Invoke(size.Width, size.Height);
    }

    public void CopyRegion(int x, int y, int width, int height, IntPtr destination, int destinationStride)
    {
        lock (_mirrorLock)
        {
            var stride = _width * BytesPerPixel;
            var rowBytes = width * BytesPerPixel;
            for (var row = y; row < y + height && row < _height; row++)
            {
                var source = new ReadOnlySpan<byte>(_mirror, row * stride + x * BytesPerPixel, rowBytes);
                unsafe
                {
                    source.CopyTo(new Span<byte>((byte*)destination + row * destinationStride + x * BytesPerPixel, rowBytes));
                }
            }
        }
    }

    // --- Input -------------------------------------------------------------------------------------

    public void SendKey(ushort scancode, bool extended, bool down)
    {
        var code = Scancode.FromU16(extended ? (ushort)(0xE000 | scancode) : scancode);
        SendInput(down ? code.AsOperationKeyPressed() : code.AsOperationKeyReleased());
    }

    public void SendMouseMove(int x, int y) =>
        SendInput(MousePosition.New((ushort)x, (ushort)y).AsMoveOperation());

    public void SendMouseButton(RdpMouseButton button, bool down, int x, int y)
    {
        SendMouseMove(x, y);
        var type = button switch
        {
            RdpMouseButton.Left => MouseButtonType.Left,
            RdpMouseButton.Right => MouseButtonType.Right,
            RdpMouseButton.Middle => MouseButtonType.Middle,
            RdpMouseButton.X1 => MouseButtonType.X1,
            _ => MouseButtonType.X2,
        };
        var mouse = MouseButton.New(type);
        SendInput(down ? mouse.AsOperationMouseButtonPressed() : mouse.AsOperationMouseButtonReleased());
    }

    public void SendWheel(int delta, bool horizontal, int x, int y)
    {
        SendMouseMove(x, y);
        SendInput(WheelRotations.New(!horizontal, (short)Math.Clamp(delta, short.MinValue, short.MaxValue)).AsOperation());
    }

    private void SendInput(Operation operation)
    {
        if (_stage is null || _framed is null) return;

        var events = _input.Apply(operation);
        if (_pointerSoftwareRendering)
        {
            ActiveStageOutputIterator outputs;
            lock (_stageLock) outputs = _stage.ProcessFastpathInput(_image!, events);
            _ = HandleOutputsAsync(outputs);
            return;
        }

        using var frame = events.Encode();
        var bytes = new byte[frame.Size];
        frame.Fill(bytes);
        _ = WriteBytesAsync(bytes);
    }

    private async Task WriteAsync(VecU8 frame)
    {
        using (frame)
        {
            var bytes = new byte[frame.Size];
            frame.Fill(bytes);
            await WriteBytesAsync(bytes);
        }
    }

    private async Task WriteBytesAsync(byte[] bytes)
    {
        try
        {
            await _framed!.Write(bytes);
        }
        catch (Exception) when (_cts.IsCancellationRequested)
        {
        }
    }

    public void Dispose()
    {
        if (_stage is not null && _framed is not null && !_cts.IsCancellationRequested)
        {
            try
            {
                // Tell the server we are leaving before the stream goes away.
                ActiveStageOutputIterator outputs;
                lock (_stageLock) outputs = _stage.GracefulShutdown();
                HandleOutputsAsync(outputs).Wait(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is IronRdpException or AggregateException)
            {
            }
        }
        _cts.Cancel();
        _framed?.GetInner().Item1.Dispose();
    }
}
