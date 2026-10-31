using Avalonia;

namespace ServerDesk.App;

internal static class Program
{
    // Avalonia is not initialized yet here: no UI types or SynchronizationContext-dependent code.
    [STAThread]
    public static void Main(string[] args) =>
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

    // Also used by the visual designer.
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
