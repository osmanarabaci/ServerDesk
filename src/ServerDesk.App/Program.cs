using Avalonia;
using Avalonia.Media;

namespace ServerDesk.App;

internal static class Program
{
    // Avalonia is not initialized yet here: no UI types or SynchronizationContext-dependent code.
    [STAThread]
    public static void Main(string[] args)
    {
        // Velopack install/update/uninstall hooks run (and exit) here, before any UI.
        Velopack.VelopackApp.Build().Run();
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    /// <summary>
    /// The design's -apple-system stack. Avalonia's macOS default (Helvetica) renders Turkish capitals
    /// without their marks under Skia (Ö → O, İ → I), so the UI font is set explicitly.
    /// </summary>
    public const string UiFontFamily = ".AppleSystemUIFont, Helvetica Neue, Segoe UI Variable Text, Segoe UI, Arial";

    public static FontManagerOptions FontOptions => new() { DefaultFamilyName = UiFontFamily };

    // Also used by the visual designer.
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(FontOptions)
            .LogToTrace();
}
