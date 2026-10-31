using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace RdpSpike;

internal sealed class MainWindow : Window
{
    private readonly TextBox _host = new() { PlaceholderText = "Sunucu (IP / ad)", Width = 180 };
    private readonly TextBox _port = new() { Text = "3389", Width = 70 };
    private readonly TextBox _domain = new() { PlaceholderText = "Domain (ops.)", Width = 120 };
    private readonly TextBox _user = new() { PlaceholderText = "Kullanıcı", Width = 130 };
    private readonly TextBox _password = new() { PlaceholderText = "Parola", PasswordChar = '•', Width = 130 };
    private readonly ComboBox _engineChoice = new() { Width = 110, ItemsSource = new[] { "IronRDP", "FreeRDP" }, SelectedIndex = 0 };
    private readonly Button _connect = new() { Content = "Bağlan" };
    private readonly Button _disconnect = new() { Content = "Kes", IsEnabled = false };
    private readonly TextBlock _status = new() { Margin = new(8, 4), FontSize = 12, Foreground = Brushes.Gray };
    private readonly RdpView _view = new();
    private readonly DispatcherTimer _statsTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _clipboardTimer = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private IRdpEngine? _engine;
    private string? _lastClipboardKey;
    private string? _transferText;
    private bool _clipboardTickRunning;
    private string _sessionText = "Bağlı değil";

    public MainWindow()
    {
        Title = "ServerDesk — RDP Spike";
        Width = 1280;
        Height = 860;

        var form = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Margin = new(8),
            Children = { _engineChoice, _host, _port, _domain, _user, _password, _connect, _disconnect },
        };

        var root = new DockPanel();
        DockPanel.SetDock(form, Dock.Top);
        var statusBar = new Border { Child = _status, Background = new SolidColorBrush(Color.Parse("#252526")) };
        DockPanel.SetDock(statusBar, Dock.Bottom);
        root.Children.Add(form);
        root.Children.Add(statusBar);
        root.Children.Add(_view);
        Content = root;

        _connect.Click += async (_, _) => await ConnectAsync();
        _disconnect.Click += (_, _) => Disconnect("Bağlantı kullanıcı tarafından kesildi");
        _statsTimer.Tick += (_, _) => UpdateStatus();
        _statsTimer.Start();
        Closed += (_, _) => _engine?.Dispose();
        UpdateStatus();
    }

    private async Task ConnectAsync()
    {
        if (!int.TryParse(_port.Text, out var port) || string.IsNullOrWhiteSpace(_host.Text) || string.IsNullOrWhiteSpace(_user.Text))
        {
            SetSession("Sunucu, port ve kullanıcı gerekli");
            return;
        }

        // Ask the server for a desktop matching the view in physical pixels (Retina-sharp).
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        var width = Math.Max(640, (int)(_view.Bounds.Width * scale)) & ~3; // multiple of 4 for older servers
        var height = Math.Max(480, (int)(_view.Bounds.Height * scale));

        var options = new RdpConnectOptions(_host.Text.Trim(), port, _user.Text.Trim(), _password.Text ?? "",
            string.IsNullOrWhiteSpace(_domain.Text) ? null : _domain.Text.Trim(), width, height);
        _password.Text = ""; // the spike never keeps the password beyond this call

        try
        {
            _engine = _engineChoice.SelectedIndex == 1 ? new FreeRdpEngine() : new IronRdpEngine();
        }
        catch (Exception ex) when (ex is DllNotFoundException or InvalidOperationException)
        {
            SetSession($"Motor yüklenemedi: {ex.Message}");
            return;
        }

        SetFormEnabled(false);
        SetSession($"{_engine.Name}: {options.Host}:{options.Port} bağlanıyor ({width}×{height})…");
        var started = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var engine = _engine;
            engine.Disconnected += reason => Dispatcher.UIThread.Post(() => { if (_engine == engine) Disconnect(reason); });
            var (w, h) = await engine.ConnectAsync(options, CancellationToken.None);
            _view.Attach(engine, w, h);
            StartClipboardSync(engine);

            var clipboard = engine.SupportsClipboard ? "pano: açık" : "pano: yok";
            var fingerprint = engine is FreeRdpEngine f && f.Fingerprint.Length > 0 ? $" · sertifika {f.Fingerprint}" : "";
            SetSession($"{engine.Name}: {options.Host} bağlı · {w}×{h} · bağlanma {started.ElapsedMilliseconds} ms · {clipboard}{fingerprint}");
        }
        catch (Exception ex)
        {
            var name = _engine.Name;
            _engine.Dispose();
            _engine = null;
            SetFormEnabled(true);
            SetSession($"{name}: bağlantı başarısız — {ex.GetType().Name}: {ex.Message}");
        }
    }

    // Clipboard (text and files): remote → local is pushed by the engine; local → remote is polled,
    // because Avalonia has no clipboard-changed event. _lastClipboardKey stops echoes both ways.
    private void StartClipboardSync(IRdpEngine engine)
    {
        if (!engine.SupportsClipboard || Clipboard is not { } clipboard) return;

        engine.RemoteClipboardText += text => Dispatcher.UIThread.Post(async () =>
        {
            _lastClipboardKey = "T:" + text;
            await clipboard.SetTextAsync(text);
        });

        engine.RemoteClipboardFiles += paths => Dispatcher.UIThread.Post(async () =>
        {
            var items = new List<IStorageItem>();
            foreach (var path in paths)
            {
                IStorageItem? item = Directory.Exists(path)
                    ? await StorageProvider.TryGetFolderFromPathAsync(path)
                    : await StorageProvider.TryGetFileFromPathAsync(path);
                if (item is not null) items.Add(item);
            }
            _lastClipboardKey = FilesKey(paths);
            await clipboard.SetFilesAsync(items);
            _transferText = $"Panoya {items.Count} öğe kopyalandı (Finder'da Cmd+V)";
            UpdateStatus();
        });

        engine.ClipboardProgress += (done, total) => Dispatcher.UIThread.Post(() =>
        {
            _transferText = $"Dosya alınıyor: {done / 1048576.0:0.0} / {total / 1048576.0:0.0} MB";
            UpdateStatus();
        });

        engine.ClipboardError += error => Dispatcher.UIThread.Post(() =>
        {
            _transferText = $"Dosya aktarımı başarısız: {error}";
            UpdateStatus();
        });

        _clipboardTimer.Tick += OnClipboardTick;
        _clipboardTimer.Start();
    }

    private static string FilesKey(IEnumerable<string> paths) =>
        "F:" + string.Join('\n', paths.Select(Path.TrimEndingDirectorySeparator).Order(StringComparer.Ordinal));

    private async void OnClipboardTick(object? sender, EventArgs e)
    {
        if (_clipboardTickRunning) return;
        if (_engine is not { SupportsClipboard: true } engine || Clipboard is not { } clipboard) return;
        _clipboardTickRunning = true;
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
                engine.SetLocalClipboardFiles(paths);
                _transferText = $"Windows'a {paths.Count} öğe sunuldu (uzakta Ctrl+V)";
                UpdateStatus();
                return;
            }

            var text = await clipboard.TryGetTextAsync();
            if (text is null || "T:" + text == _lastClipboardKey) return;
            _lastClipboardKey = "T:" + text;
            engine.SetLocalClipboardText(text);
        }
        finally
        {
            _clipboardTickRunning = false;
        }
    }

    private void StopClipboardSync()
    {
        _clipboardTimer.Stop();
        _clipboardTimer.Tick -= OnClipboardTick;
        _lastClipboardKey = null;
        _transferText = null;
    }

    private void Disconnect(string reason)
    {
        if (_engine is null) return;
        StopClipboardSync();
        _view.Detach();
        _engine.Dispose();
        _engine = null;
        SetFormEnabled(true);
        SetSession(reason);
    }

    private void SetFormEnabled(bool enabled)
    {
        foreach (var control in new Control[] { _engineChoice, _host, _port, _domain, _user, _password, _connect })
            control.IsEnabled = enabled;
        _disconnect.IsEnabled = !enabled;
    }

    private void SetSession(string text)
    {
        _sessionText = text;
        Console.WriteLine($"[session] {text}");
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        var (frames, updates) = _view.TakeStats();
        _status.Text = _engine is null
            ? _sessionText
            : $"{_sessionText}{(_transferText is null ? "" : "  ·  " + _transferText)}  ·  ekrana çizim: {frames}/s  ·  motor güncellemesi: {updates}/s  ·  bellek: {GC.GetTotalMemory(false) / (1024 * 1024)} MB managed";
    }
}
