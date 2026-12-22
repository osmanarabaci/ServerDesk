using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ServerDesk.App.ViewModels;
using ServerDesk.Infrastructure.Rdp;

namespace ServerDesk.App.Views;

/// <summary>
/// RDP pane: sizes the session to the pane, attaches the desktop view, and syncs the clipboard
/// (text and files). Local → remote is polled because Avalonia has no clipboard-changed event.
/// </summary>
public sealed partial class RdpPane : UserControl
{
    private readonly DispatcherTimer _clipboardTimer = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private RdpSessionViewModel? _vm;
    private IRdpSession? _attached;
    private string? _lastClipboardKey;
    private bool _tickRunning;

    public RdpPane()
    {
        InitializeComponent();
        _clipboardTimer.Tick += async (_, _) => await GuardClipboardAsync(SyncLocalClipboardAsync);
        DesktopHost.SizeChanged += (_, _) => AttachSize();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null) _vm.PropertyChanged -= OnVmChanged;
        _vm = DataContext as RdpSessionViewModel;
        if (_vm is null) return;
        _vm.PropertyChanged += OnVmChanged;
        AttachSession();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _clipboardTimer.Stop();
        DetachSession();
    }

    private void AttachSize()
    {
        if (_vm is null || DesktopHost.Bounds.Width < 1) return;
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        _vm.Attach((int)(DesktopHost.Bounds.Width * scale), (int)(DesktopHost.Bounds.Height * scale));
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RdpSessionViewModel.Session)) AttachSession();
    }

    private void AttachSession()
    {
        if (_vm?.Session is not { } session)
        {
            DetachSession();
            return;
        }
        if (ReferenceEquals(session, _attached)) return;
        DetachSession();
        _attached = session;
        Desktop.Attach(session, _vm.DesktopWidth, _vm.DesktopHeight);
        session.RemoteClipboardText += OnRemoteText;
        session.RemoteClipboardFiles += OnRemoteFiles;
        session.ClipboardProgress += OnProgress;
        session.ClipboardError += OnClipboardError;
        _lastClipboardKey = null;
        _clipboardTimer.Start();
    }

    private void DetachSession()
    {
        if (_attached is not { } session) return;
        session.RemoteClipboardText -= OnRemoteText;
        session.RemoteClipboardFiles -= OnRemoteFiles;
        session.ClipboardProgress -= OnProgress;
        session.ClipboardError -= OnClipboardError;
        _clipboardTimer.Stop();
        Desktop.Detach();
        _attached = null;
    }

    private IClipboard? Clipboard => TopLevel.GetTopLevel(this)?.Clipboard;

    /// <summary>
    /// Another app can hold the clipboard, and a copied file can be gone already: the pane says so and
    /// the session goes on. The poll would otherwise raise the same error every tick.
    /// </summary>
    private async Task GuardClipboardAsync(Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (Exception ex)
        {
            TransferText.Text = $"Panoya erişilemedi: {ex.Message}";
        }
    }

    private void OnRemoteText(string text) => Dispatcher.UIThread.Post(async () => await GuardClipboardAsync(async () =>
    {
        _lastClipboardKey = "T:" + text;
        if (Clipboard is { } clipboard) await clipboard.SetTextAsync(text);
    }));

    private void OnRemoteFiles(IReadOnlyList<string> paths) => Dispatcher.UIThread.Post(async () => await GuardClipboardAsync(async () =>
    {
        if (TopLevel.GetTopLevel(this) is not { Clipboard: { } clipboard, StorageProvider: { } storage }) return;
        var items = new List<IStorageItem>();
        foreach (var path in paths)
        {
            IStorageItem? item = Directory.Exists(path)
                ? await storage.TryGetFolderFromPathAsync(new Uri(path))
                : await storage.TryGetFileFromPathAsync(new Uri(path));
            if (item is not null) items.Add(item);
        }
        _lastClipboardKey = FilesKey(paths);
        await clipboard.SetFilesAsync(items);
        TransferText.Text = $"Panoya {items.Count} öğe kopyalandı";
    }));

    private void OnProgress(long done, long total) => Dispatcher.UIThread.Post(() =>
        TransferText.Text = $"Dosya alınıyor: {done / 1048576.0:0.0} / {total / 1048576.0:0.0} MB");

    private void OnClipboardError(string error) => Dispatcher.UIThread.Post(() => TransferText.Text = $"Aktarım başarısız: {error}");

    private static string FilesKey(IEnumerable<string> paths) =>
        "F:" + string.Join('\n', paths.Select(Path.TrimEndingDirectorySeparator).Order(StringComparer.Ordinal));

    private async void OnSyncClipboard(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _lastClipboardKey = null;
        await GuardClipboardAsync(SyncLocalClipboardAsync);
    }

    private async Task SyncLocalClipboardAsync()
    {
        if (_tickRunning || _attached is not { SupportsClipboard: true } session || Clipboard is not { } clipboard) return;
        _tickRunning = true;
        try
        {
            // Finder also puts file names on the clipboard as text: files take precedence.
            var files = await clipboard.TryGetFilesAsync();
            var paths = files?.Select(f => f.TryGetLocalPath()).OfType<string>().ToList() ?? [];
            if (paths.Count > 0)
            {
                var key = FilesKey(paths);
                if (key == _lastClipboardKey) return;
                _lastClipboardKey = key;
                session.SetLocalClipboardFiles(paths);
                TransferText.Text = $"{paths.Count} öğe sunuldu (uzakta Ctrl+V)";
                return;
            }

            var text = await clipboard.TryGetTextAsync();
            if (text is null || "T:" + text == _lastClipboardKey) return;
            _lastClipboardKey = "T:" + text;
            session.SetLocalClipboardText(text);
        }
        finally
        {
            _tickRunning = false;
        }
    }
}
