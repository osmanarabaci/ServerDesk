using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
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

    /// <summary>
    /// Called when this session's tab is shown: refits to the (possibly new) size and takes the keyboard.
    /// The native web view needs focus as well as xterm inside it, or keys keep going to the tab bar.
    /// </summary>
    public void Activate()
    {
        if (!_ready) return;
        _ = _webView.InvokeScript("sd.fit()");
        _webView.Focus();
        Focus();
    }

    private ShellViewModel? Shell => TopLevel.GetTopLevel(this)?.DataContext as ShellViewModel;

    private ShellViewModel? _watched;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _watched = Shell;
        if (_watched is not null) _watched.PropertyChanged += OnShellPropertyChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_watched is not null) _watched.PropertyChanged -= OnShellPropertyChanged;
        _watched = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnShellPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.TerminalFontSize)) ApplyFontSize();
    }

    /// <summary>Ayarlar › Terminal yazı boyutu.</summary>
    private void ApplyFontSize()
    {
        if (_ready && Shell is { } shell)
            _ = _webView.InvokeScript($"sd.setFontSize({shell.TerminalFontSize.ToString(System.Globalization.CultureInfo.InvariantCulture)})");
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
                ApplyFontSize();
                session.Attach(this, msg.GetProperty("cols").GetInt32(), msg.GetProperty("rows").GetInt32());
                break;
            case "data":
                Shell?.NoteActivity(); // keys typed here never reach the window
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
            case "shortcut":
                RunShortcut(msg);
                break;
        }
    }

    /// <summary>An app shortcut typed in the terminal (see terminal.js): run as if the window had the key.</summary>
    private void RunShortcut(JsonElement msg)
    {
        var code = msg.GetProperty("code").GetString() ?? "";
        Key? key = code switch
        {
            "Tab" => Key.Tab,
            "BracketLeft" => Key.OemOpenBrackets,
            "BracketRight" => Key.OemCloseBrackets,
            "Comma" => Key.OemComma,
            _ when code.StartsWith("Key", StringComparison.Ordinal) && code.Length == 4 => Key.A + (code[3] - 'A'),
            _ when code.StartsWith("Digit", StringComparison.Ordinal) && code.Length == 6 => Key.D0 + (code[5] - '0'),
            _ => null,
        };
        var symbol = msg.GetProperty("key").GetString();
        if (key is null && symbol != "/") return;
        var mods = msg.GetProperty("ctrl").GetBoolean()
            ? KeyModifiers.Control
            : OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (msg.GetProperty("shift").GetBoolean()) mods |= KeyModifiers.Shift;
        (TopLevel.GetTopLevel(this) as Views.MainWindow)?.TryShortcut(key ?? Key.None, symbol, mods);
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
