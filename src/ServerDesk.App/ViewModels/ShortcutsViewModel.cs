using CommunityToolkit.Mvvm.Input;

namespace ServerDesk.App.ViewModels;

public sealed record Shortcut(string Keys, string Action);

public sealed record ShortcutGroup(string Title, IReadOnlyList<Shortcut> Items);

/// <summary>The keyboard shortcuts (⌘/), with ⌘ on macOS and Ctrl elsewhere.</summary>
public sealed partial class ShortcutsViewModel : IPrompt<bool>
{
    private readonly TaskCompletionSource<bool> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ShortcutsViewModel(bool mac)
    {
        var c = mac ? "⌘" : "Ctrl+";
        var shift = mac ? "⇧" : "Shift+";
        var ctrl = mac ? "⌃" : "Ctrl+";
        Groups =
        [
            new("Genel",
            [
                new($"{c}K", "Quick Connect"),
                new($"{c}N", "Sunucu ekle"),
                new($"{c}F", "Ara"),
                new($"{c}1 … {c}7", "Sayfalar (Dashboard … Komutlar)"),
                new($"{shift}{c}K", "Kimlik profilleri"),
                new($"{c}L", "Kasayı kilitle"),
                new(mac ? "⌃⌘S" : "Ctrl+Alt+S", "Kenar çubuğunu aç / kapat"),
                new($"{c},", "Ayarlar"),
                new($"{c}/", "Bu liste"),
                new("Esc", "Pencereyi kapat / vazgeç"),
            ]),
            new("Sunucular",
            [
                new("Enter", "Birincil bağlantıyı aç"),
                new($"{c}Enter", "Ayrıntılar"),
                new(mac ? "⌫" : "Delete", "Seçili sunucuları sil"),
                new("F2", "Seçili grubu yeniden adlandır, yoksa sunucuyu düzenle"),
                new("Sağ tık", "Sunucu menüsü"),
            ]),
            new("Terminal",
            [
                new($"{c}T", "Aynı sunucuya yeni sekme"),
                new($"{c}W", "Sekmeyi kapat (onaylı)"),
                new($"{ctrl}Tab  /  {c}{shift}]", "Sonraki sekme"),
                new($"{ctrl}{shift}Tab  /  {c}{shift}[", "Önceki sekme"),
                new($"{c}D", "Yan yana görünüm"),
                new($"{c}C  /  {c}V", mac ? "Kopyala / yapıştır" : "Kopyala / yapıştır (terminalde Ctrl+Shift+C / V)"),
            ]),
            .. (mac ? [] : new[] { new ShortcutGroup("Terminal içindeyken",
            [
                new("Ctrl+Shift+…", "Uygulama kısayolları (T, W, D, K…); Ctrl+W, Ctrl+K, Ctrl+D kabukta kalır"),
            ]) }),
            new("SFTP", [new("F2", "Seçili uzak dosyayı yeniden adlandır")]),
        ];
    }

    public IReadOnlyList<ShortcutGroup> Groups { get; }

    public Task<bool> Result => _result.Task;

    [RelayCommand]
    public void Cancel() => _result.TrySetResult(false);
}
