namespace ServerDesk.App.ViewModels;

/// <summary>A label/value line in the "Bilgiler" and "Kayıt" lists.</summary>
public sealed record InfoPair(string Key, string Value);

/// <summary>Health rows shown empty until monitoring arrives in F3.</summary>
public static class HealthPlaceholder
{
    public static IReadOnlyList<string> Bars { get; } = ["CPU", "RAM", "Disk"];
}
