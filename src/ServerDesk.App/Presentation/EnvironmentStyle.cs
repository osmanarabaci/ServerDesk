using Avalonia.Media;
using Avalonia.Media.Immutable;
using ServerDesk.Core.Inventory;

namespace ServerDesk.App.Presentation;

/// <summary>
/// Environment badge colors and labels (design ENV table). The background is the color at 0x22 alpha,
/// as in the design's <c>color + '22'</c>.
/// </summary>
public sealed record EnvironmentStyle(string Label, string Name, IImmutableSolidColorBrush Color, IImmutableSolidColorBrush Background)
{
    private static EnvironmentStyle Create(string label, string name, uint rgb) => new(
        label, name,
        new ImmutableSolidColorBrush(Avalonia.Media.Color.FromUInt32(0xFF000000 | rgb)),
        new ImmutableSolidColorBrush(Avalonia.Media.Color.FromUInt32(0x22000000 | rgb)));

    public static EnvironmentStyle Production { get; } = Create("PRD", "Production", 0xFF3B30);
    public static EnvironmentStyle Staging { get; } = Create("STG", "Staging", 0xFF9500);
    public static EnvironmentStyle Development { get; } = Create("DEV", "Development", 0x28A745);
    public static EnvironmentStyle Test { get; } = Create("TEST", "Test", 0xAF52DE);
    public static EnvironmentStyle Unspecified { get; } = Create("—", "Belirtilmemiş", 0x8E8E93);

    public static EnvironmentStyle For(ServerEnvironment environment) => environment switch
    {
        ServerEnvironment.Production => Production,
        ServerEnvironment.Staging => Staging,
        ServerEnvironment.Development => Development,
        ServerEnvironment.Test => Test,
        _ => Unspecified,
    };

    /// <summary>Environments in the order the UI lists them.</summary>
    public static IReadOnlyList<ServerEnvironment> Ordered { get; } =
    [
        ServerEnvironment.Production,
        ServerEnvironment.Staging,
        ServerEnvironment.Development,
        ServerEnvironment.Test,
        ServerEnvironment.Unspecified,
    ];
}

public static class OsText
{
    public static string For(ServerOs os) => os switch
    {
        ServerOs.Linux => "Linux",
        ServerOs.Windows => "Windows",
        _ => "Bilinmiyor",
    };

    public static string ProtocolName(EndpointProtocol protocol) => protocol switch
    {
        EndpointProtocol.Ssh => "SSH",
        EndpointProtocol.Rdp => "RDP",
        EndpointProtocol.Mssql => "MSSQL",
        EndpointProtocol.PostgreSql => "PostgreSQL",
        EndpointProtocol.MySql => "MySQL",
        _ => protocol.ToString(),
    };

    /// <summary>Material Symbols name for the protocol.</summary>
    public static string ProtocolIcon(EndpointProtocol protocol) => protocol switch
    {
        EndpointProtocol.Ssh => "terminal",
        EndpointProtocol.Rdp => "desktop_windows",
        _ => "database",
    };
}
