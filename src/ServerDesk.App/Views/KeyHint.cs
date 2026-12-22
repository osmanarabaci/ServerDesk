using Avalonia.Markup.Xaml;

namespace ServerDesk.App.Views;

/// <summary>
/// Text with shortcuts written the macOS way ("Ayarlar (⌘,)"), shown with this platform's keys:
/// Windows has no ⌘ or ⌫. In XAML: <c>{v:KeyHint 'Ayarlar (⌘,)'}</c>.
/// </summary>
public sealed class KeyHint(string text) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) => Localize(text);

    public static string Localize(string text) => Localize(text, OperatingSystem.IsMacOS());

    internal static string Localize(string text, bool mac)
    {
        ArgumentNullException.ThrowIfNull(text);
        return mac
            ? text
            : text.Replace("⌃⌘", "Ctrl+Alt+", StringComparison.Ordinal)
                .Replace("⌘⇧", "Ctrl+Shift+", StringComparison.Ordinal)
                .Replace("⌘", "Ctrl+", StringComparison.Ordinal)
                .Replace("↵", "Enter", StringComparison.Ordinal)
                .Replace("⌫", "Delete", StringComparison.Ordinal);
    }
}
