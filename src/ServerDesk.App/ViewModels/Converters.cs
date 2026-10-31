using Avalonia.Data.Converters;

namespace ServerDesk.App.ViewModels;

public static class Converters
{
    /// <summary>Folder icons are drawn filled, files outlined (design: FILL 1 for remote folders).</summary>
    public static IValueConverter IsFolder { get; } =
        new FuncValueConverter<string?, bool>(icon => icon is "folder" or "folder_open");

}
