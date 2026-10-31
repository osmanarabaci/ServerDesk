using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace ServerDesk.App.Tests;

/// <summary>
/// Renders the app icon (the lock screen's logo: green "dns" symbol on a dark rounded square) at
/// 1024×1024 with the app's own icon font. Runs only from build/icon/make-icons.sh, which sets
/// SERVERDESK_ICON_OUT; skipped in normal test runs.
/// </summary>
public sealed class AppIconRenderer
{
    [AvaloniaFact]
    public void RenderIcon()
    {
        var output = Environment.GetEnvironmentVariable("SERVERDESK_ICON_OUT");
        Assert.SkipWhen(string.IsNullOrEmpty(output), "Only for build/icon/make-icons.sh.");

        // macOS icon grid: an 824 pt rounded square centred on the 1024 canvas, leaving room for the shadow.
        var tile = new Border
        {
            Width = 824,
            Height = 824,
            CornerRadius = new CornerRadius(185),
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.Parse("#2A2C31"), 0), new GradientStop(Color.Parse("#16171A"), 1) },
            },
            BorderBrush = new SolidColorBrush(Color.Parse("#1FFFFFFF")),
            BorderThickness = new Thickness(4),
            BoxShadow = BoxShadows.Parse("0 20 40 0 #59000000"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = "dns",
                FontFamily = (FontFamily)Application.Current!.FindResource("IconFont")!,
                FontSize = 470,
                Foreground = new SolidColorBrush(Color.Parse("#5FD38D")),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        // A bitmap (not a window frame) keeps the transparent corners.
        var canvas = new Panel { Width = 1024, Height = 1024, Background = Brushes.Transparent, Children = { tile } };
        canvas.Measure(new Size(1024, 1024));
        canvas.Arrange(new Rect(0, 0, 1024, 1024));
        using var bitmap = new RenderTargetBitmap(new PixelSize(1024, 1024));
        bitmap.Render(canvas);
        bitmap.Save(output!, new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }
}
