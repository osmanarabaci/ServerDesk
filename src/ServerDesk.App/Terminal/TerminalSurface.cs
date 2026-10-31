using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using ServerDesk.App.ViewModels;

namespace ServerDesk.App.Terminal;

/// <summary>
/// xterm.js in a <see cref="NativeWebView"/> (WKWebView on macOS, WebView2 on Windows), bridged to a
/// <see cref="TerminalSessionViewModel"/>. One surface per session; it stays alive while its tab is
/// hidden so scrollback survives tab switches. Bridge protocol: Terminal/web/terminal.js.
/// </summary>
public sealed class TerminalSurface : ContentControl, ITerminalSurface
{
    private readonly NativeWebView _webView = new();
    private TerminalSessionViewModel? _session;
    private bool _ready;

    public TerminalSurface()
    {
        Background = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#1B1C1F"));
        Content = _webView;
        _webView.WebMessageReceived += OnWebMessage;
        _webView.NavigateToString(TerminalPage.Content);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _session = DataContext as TerminalSessionViewModel;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        // A tab that becomes visible again refits to its (possibly new) size and takes focus.
        if (change.Property == IsVisibleProperty && IsVisible && _ready)
        {
            _ = _webView.InvokeScript("sd.fit()");
            Focus();
        }
    }

    private void OnWebMessage(object? sender, WebMessageReceivedEventArgs e)
    {
        if (e.Body is null || _session is not { } session) return;
        using var doc = JsonDocument.Parse(e.Body);
        var msg = doc.RootElement;
        switch (msg.GetProperty("t").GetString())
        {
            case "ready":
                _ready = true;
                session.Attach(this, msg.GetProperty("cols").GetInt32(), msg.GetProperty("rows").GetInt32());
                break;
            case "data":
                session.Input(msg.GetProperty("d").GetString() ?? "");
                break;
            case "enter":
                _ = session.EnterAsync(msg.GetProperty("line").GetString() ?? "");
                break;
            case "lines":
                _ = session.PasteLinesAsync(msg.GetProperty("d").GetString() ?? "");
                break;
            case "resize":
                session.Resize(msg.GetProperty("cols").GetInt32(), msg.GetProperty("rows").GetInt32());
                break;
            case "copy":
                if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
                    _ = clipboard.SetTextAsync(msg.GetProperty("text").GetString() ?? "");
                break;
            case "paste":
                _ = PasteFromClipboardAsync();
                break;
        }
    }

    private async Task PasteFromClipboardAsync()
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        if (await clipboard.TryGetTextAsync() is { Length: > 0 } text) await PasteAsync(text);
    }

    public async Task WriteAsync(byte[] data) =>
        await _webView.InvokeScript($"sd.write('{Convert.ToBase64String(data)}')");

    public async Task PasteAsync(string text) =>
        await _webView.InvokeScript($"sd.paste({JsonSerializer.Serialize(text)})");

    public void Focus() => _ = _webView.InvokeScript("sd.focus()");
}
