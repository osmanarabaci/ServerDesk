using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

using ServerDesk.Infrastructure.Rdp;

namespace ServerDesk.App.Rdp;

/// <summary>
/// Shows an <see cref="IRdpSession"/> desktop image and forwards keyboard and mouse input to it.
/// Dirty regions from the engine are merged and copied into a <see cref="WriteableBitmap"/> at most
/// once per UI dispatch.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "Controls are not disposed; the bitmap is released in Detach and when the view leaves the visual tree.")]
public sealed class RdpView : Control
{
    private readonly object _dirtyGate = new();
    private IRdpSession? _engine;
    private WriteableBitmap? _bitmap;
    private PixelRect? _dirty;
    private bool _copyScheduled;
    private bool _resizePending;

    // On macOS ⌘ shortcuts become Ctrl shortcuts on the remote desktop; elsewhere keys go through as they are.
    private readonly CommandKeys? _commandKeys = OperatingSystem.IsMacOS() ? new CommandKeys() : null;
    private int _desktopWidth;
    private int _desktopHeight;

    public RdpView()
    {
        Focusable = true;
        ClipToBounds = true;
    }

    /// <summary>Frames copied to the screen since the last <see cref="TakeStats"/>.</summary>
    private int _framesPresented;

    /// <summary>Engine update notifications since the last <see cref="TakeStats"/>.</summary>
    private int _updatesReceived;

    public void Attach(IRdpSession engine, int width, int height)
    {
        _engine = engine;
        _engine.FrameUpdated += OnFrameUpdated;
        _engine.DesktopResized += OnDesktopResized;
        CreateBitmap(width, height);
        // Updates drawn before attaching were not observed: copy the whole desktop once.
        OnFrameUpdated(0, 0, width, height);
        Focus();
    }

    public void Detach()
    {
        if (_engine is not null)
        {
            _engine.FrameUpdated -= OnFrameUpdated;
            _engine.DesktopResized -= OnDesktopResized;
        }

        _engine = null;
        _bitmap?.Dispose();
        _bitmap = null;
        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Detach();
    }

    public (int Frames, int Updates) TakeStats() =>
        (Interlocked.Exchange(ref _framesPresented, 0), Interlocked.Exchange(ref _updatesReceived, 0));

    private void CreateBitmap(int width, int height)
    {
        _desktopWidth = width;
        _desktopHeight = height;
        var format = _engine!.PixelFormat == RdpPixelFormat.Bgra8888 ? PixelFormats.Bgra8888 : PixelFormats.Rgba8888;
        _bitmap?.Dispose();
        _bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), format, AlphaFormat.Opaque);
    }

    private void OnDesktopResized(int width, int height)
    {
        lock (_dirtyGate)
        {
            _resizePending = true;
            _desktopWidth = width;
            _desktopHeight = height;
            _dirty = new PixelRect(0, 0, width, height);
        }
        ScheduleCopy();
    }

    private void OnFrameUpdated(int x, int y, int width, int height)
    {
        Interlocked.Increment(ref _updatesReceived);
        var rect = new PixelRect(x, y, width, height);
        lock (_dirtyGate)
        {
            _dirty = _dirty is { } current ? current.Union(rect) : rect;
        }
        ScheduleCopy();
    }

    private void ScheduleCopy()
    {
        lock (_dirtyGate)
        {
            if (_copyScheduled) return;
            _copyScheduled = true;
        }
        Dispatcher.UIThread.Post(CopyDirty, DispatcherPriority.Render);
    }

    private void CopyDirty()
    {
        PixelRect? dirty;
        bool resize;
        lock (_dirtyGate)
        {
            dirty = _dirty;
            resize = _resizePending;
            _dirty = null;
            _resizePending = false;
            _copyScheduled = false;
        }

        if (_engine is null) return;
        if (resize) CreateBitmap(_desktopWidth, _desktopHeight);
        if (_bitmap is null || dirty is not { } rect) return;

        rect = rect.Intersect(new PixelRect(0, 0, _bitmap.PixelSize.Width, _bitmap.PixelSize.Height));
        if (rect.Width <= 0 || rect.Height <= 0) return;

        using (var buffer = _bitmap.Lock())
        {
            _engine.CopyRegion(rect.X, rect.Y, rect.Width, rect.Height, buffer.Address, buffer.RowBytes);
        }

        Interlocked.Increment(ref _framesPresented);
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Brushes.Black, new Rect(Bounds.Size));
        if (_bitmap is null) return;
        context.DrawImage(_bitmap, new Rect(_bitmap.Size), new Rect(Bounds.Size));
    }

    // --- Input -------------------------------------------------------------------------------------

    private (int X, int Y) ToDesktop(Point point)
    {
        if (Bounds.Width <= 0 || Bounds.Height <= 0) return (0, 0);
        var x = (int)(point.X * _desktopWidth / Bounds.Width);
        var y = (int)(point.Y * _desktopHeight / Bounds.Height);
        return (Math.Clamp(x, 0, _desktopWidth - 1), Math.Clamp(y, 0, _desktopHeight - 1));
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (_engine is not null)
        {
            if (_commandKeys is not null) Send(_commandKeys.KeyDown(e.PhysicalKey));
            else if (KeyMap.TryGet(e.PhysicalKey, out var code, out var extended)) _engine.SendKey(code, extended, down: true);
            e.Handled = true; // keep Tab/arrows from moving Avalonia focus
        }
        base.OnKeyDown(e);
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (_engine is not null)
        {
            if (_commandKeys is not null) Send(_commandKeys.KeyUp(e.PhysicalKey));
            else if (KeyMap.TryGet(e.PhysicalKey, out var code, out var extended)) _engine.SendKey(code, extended, down: false);
            e.Handled = true;
        }
        base.OnKeyUp(e);
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        if (_commandKeys is not null) Send(_commandKeys.Reset());
        base.OnLostFocus(e);
    }

    private void Send(IReadOnlyList<CommandKeys.Stroke> strokes)
    {
        foreach (var stroke in strokes) _engine?.SendKey(stroke.Code, stroke.Extended, stroke.Down);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_engine is null) return;
        var (x, y) = ToDesktop(e.GetPosition(this));
        _engine.SendMouseMove(x, y);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        SendButton(e.GetCurrentPoint(this), down: true);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        SendButton(e.GetCurrentPoint(this), down: false);
        e.Handled = true;
    }

    private void SendButton(PointerPoint point, bool down)
    {
        if (_engine is null) return;
        RdpMouseButton? button = point.Properties.PointerUpdateKind switch
        {
            PointerUpdateKind.LeftButtonPressed or PointerUpdateKind.LeftButtonReleased => RdpMouseButton.Left,
            PointerUpdateKind.RightButtonPressed or PointerUpdateKind.RightButtonReleased => RdpMouseButton.Right,
            PointerUpdateKind.MiddleButtonPressed or PointerUpdateKind.MiddleButtonReleased => RdpMouseButton.Middle,
            PointerUpdateKind.XButton1Pressed or PointerUpdateKind.XButton1Released => RdpMouseButton.X1,
            PointerUpdateKind.XButton2Pressed or PointerUpdateKind.XButton2Released => RdpMouseButton.X2,
            _ => null,
        };
        if (button is null) return;
        var (x, y) = ToDesktop(point.Position);
        _engine.SendMouseButton(button.Value, down, x, y);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (_engine is null) return;
        var (x, y) = ToDesktop(e.GetPosition(this));
        if (e.Delta.Y != 0) _engine.SendWheel((int)Math.Round(e.Delta.Y * 120), horizontal: false, x, y);
        if (e.Delta.X != 0) _engine.SendWheel((int)Math.Round(e.Delta.X * 120), horizontal: true, x, y);
        e.Handled = true;
    }
}
