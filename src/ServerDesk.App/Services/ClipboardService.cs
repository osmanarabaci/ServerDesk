using Avalonia.Input.Platform;
using Avalonia.Threading;

namespace ServerDesk.App.Services;

/// <summary>
/// Copies secrets to the system clipboard and clears them again after <see cref="ClearAfter"/>, or
/// when the vault locks, but only if the clipboard still holds what we put there.
/// </summary>
public sealed class ClipboardService
{
    public static readonly TimeSpan ClearAfter = TimeSpan.FromSeconds(30);

    private readonly Func<IClipboard?> _clipboard;
    private readonly DispatcherTimer _timer = new() { Interval = ClearAfter };
    private string? _owned;

    public ClipboardService(Func<IClipboard?> clipboard)
    {
        _clipboard = clipboard;
        _timer.Tick += async (_, _) => await ClearIfOwnedAsync();
    }

    /// <summary>Copies text that is not secret (an address); it stays on the clipboard.</summary>
    public async Task CopyTextAsync(string text)
    {
        if (_clipboard() is not { } clipboard) return;
        await clipboard.SetTextAsync(text);
    }

    public async Task CopySecretAsync(string text)
    {
        if (_clipboard() is not { } clipboard) return;
        await clipboard.SetTextAsync(text);
        _owned = text;
        _timer.Stop();
        _timer.Start();
    }

    public async Task ClearIfOwnedAsync()
    {
        _timer.Stop();
        if (_owned is null || _clipboard() is not { } clipboard) return;
        var current = await clipboard.TryGetTextAsync();
        if (current == _owned) await clipboard.ClearAsync();
        _owned = null;
    }
}
