using Avalonia;
using Avalonia.Headless;
using ServerDesk.App.Tests;

[assembly: AvaloniaTestApplication(typeof(TestAppBuilder))]

namespace ServerDesk.App.Tests;

/// <summary>Real Skia rendering (not the headless stub) so snapshots show actual pixels and fonts.</summary>
public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UseSkia()
            .With(Program.FontOptions)
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}
