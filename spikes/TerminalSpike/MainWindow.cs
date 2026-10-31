using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace TerminalSpike;

internal sealed class MainWindow : Window
{
    private const int MaxChunkBytes = 256 * 1024;

    private readonly NativeWebView _webView = new();
    private readonly TextBlock _status = new() { Margin = new(8, 4), FontSize = 12, Foreground = Brushes.Gray };
    private readonly SpikeOptions _options;
    private SshTerminalSession? _session;
    private readonly object _flushGate = new();
    private bool _flushScheduled;
    private string _renderer = "?";

    public MainWindow(SpikeOptions options)
    {
        _options = options;
        Title = "ServerDesk — Terminal Spike";
        Width = 1000;
        Height = 650;

        var root = new DockPanel();
        var statusBar = new Border { Child = _status, Background = new SolidColorBrush(Color.Parse("#252526")) };
        DockPanel.SetDock(statusBar, Dock.Bottom);
        root.Children.Add(statusBar);
        root.Children.Add(_webView);
        Content = root;

        _webView.WebMessageReceived += OnWebMessage;
        _webView.NavigateToString(TerminalPage.Build());
        SetStatus("Sayfa yükleniyor…");

        Closed += (_, _) => _session?.Dispose();
    }

    private void OnWebMessage(object? sender, WebMessageReceivedEventArgs e)
    {
        if (e.Body is null) return;
        using var doc = JsonDocument.Parse(e.Body);
        var msg = doc.RootElement;

        switch (msg.GetProperty("t").GetString())
        {
            case "ready":
                _renderer = msg.GetProperty("renderer").GetString() ?? "?";
                _ = ConnectAsync(msg.GetProperty("cols").GetInt32(), msg.GetProperty("rows").GetInt32());
                break;
            case "renderer":
                _renderer = msg.GetProperty("name").GetString() ?? "?";
                break;
            case "data":
                _session?.Write(msg.GetProperty("d").GetString() ?? "");
                break;
            case "resize":
                _session?.Resize(msg.GetProperty("cols").GetInt32(), msg.GetProperty("rows").GetInt32());
                break;
            case "copy":
                _ = Clipboard?.SetTextAsync(msg.GetProperty("text").GetString() ?? "");
                break;
            case "paste":
                _ = PasteAsync();
                break;
        }
    }

    private async Task ConnectAsync(int columns, int rows)
    {
        SetStatus($"{_options.User}@{_options.Host}:{_options.Port} bağlanıyor…");
        try
        {
            _session = new SshTerminalSession(_options.Host, _options.Port, _options.User, _options.KeyPath);
            _session.OutputAvailable += ScheduleFlush;
            _session.Closed += reason => Dispatcher.UIThread.Post(() => SetStatus(reason));
            await _session.ConnectAsync(columns, rows, CancellationToken.None);
            SetStatus($"Bağlı: {_options.User}@{_options.Host}:{_options.Port} · {_session.HostKeyFingerprint}");
        }
        catch (Exception ex)
        {
            SetStatus($"Bağlantı başarısız: {ex.Message}");
        }
    }

    private void ScheduleFlush()
    {
        lock (_flushGate)
        {
            if (_flushScheduled) return;
            _flushScheduled = true;
        }
        Dispatcher.UIThread.Post(() => _ = FlushAsync(), DispatcherPriority.Background);
    }

    private async Task FlushAsync()
    {
        while (_session?.TryDrain(MaxChunkBytes) is { } chunk)
        {
            // Awaiting each write keeps the webview from queueing unbounded script calls.
            await _webView.InvokeScript($"sd.write('{Convert.ToBase64String(chunk)}')");
        }

        lock (_flushGate) _flushScheduled = false;

        // Data may have arrived between the last drain and clearing the flag.
        if (_session?.HasPending == true) ScheduleFlush();
    }

    private async Task PasteAsync()
    {
        if (Clipboard is null) return;
        var text = await Clipboard.TryGetTextAsync();
        if (string.IsNullOrEmpty(text)) return;
        await _webView.InvokeScript($"sd.paste({JsonSerializer.Serialize(text)})");
    }

    private void SetStatus(string text)
    {
        _status.Text = $"{text}  ·  renderer: {_renderer}";
        Console.WriteLine($"[status] {_status.Text}");
    }
}
