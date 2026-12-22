using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerDesk.App.Presentation;
using ServerDesk.App.Services;
using ServerDesk.Core.Commands;
using ServerDesk.Core.Inventory;
using ServerDesk.Infrastructure.Ssh;

namespace ServerDesk.App.ViewModels;

public sealed partial class HistoryRow : ObservableObject
{
    public HistoryRow(CommandHistoryEntry entry, IBrush environmentColor, bool isFavorite)
    {
        Entry = entry;
        EnvironmentColor = environmentColor;
        IsFavorite = isFavorite;
    }

    public CommandHistoryEntry Entry { get; }

    public string Command => Entry.Command;

    public string ServerName => Entry.ServerName;

    public IBrush EnvironmentColor { get; }

    public string Time
    {
        get
        {
            var local = Entry.At.ToLocalTime();
            return local.Date == DateTime.Today
                ? local.ToString("HH:mm", CultureInfo.InvariantCulture)
                : local.ToString("d MMM HH:mm", CultureInfo.GetCultureInfo("tr-TR"));
        }
    }

    public string ExitText => Entry.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "—";

    public IBrush ExitColor => Entry.ExitCode is { } code and not 0 ? CommandCenterViewModel.Red : CommandCenterViewModel.Secondary;

    public string SourceText => Entry.Source switch
    {
        CommandSource.Interactive => "Etkileşimli",
        CommandSource.Database => "Veritabanı",
        _ => "Komut Merkezi",
    } + (Entry.Confirmed ? " · onaylı" : "");

    public bool IsFavorite { get; }

    public string StarIcon => "star";

    public IBrush StarColor => IsFavorite ? CommandCenterViewModel.Star : CommandCenterViewModel.Tertiary;
}

public sealed record SavedCommandRow(SavedCommand Command, string Detail)
{
    public string Name => Command.Name;

    public string Text => Command.Command;
}

public sealed record RuleRow(string Name, string Example);

/// <summary>
/// Komut Merkezi (design: commands): history, favorites, templates and critical-command rules.
/// Commands run over their own SSH exec channel; critical ones on Production need the server name typed.
/// </summary>
public sealed partial class CommandCenterViewModel : ObservableObject
{
    internal static readonly IBrush Red = new SolidColorBrush(Color.Parse("#FF3B30"));
    internal static readonly IBrush Secondary = new SolidColorBrush(Color.Parse("#8E8E93"));
    internal static readonly IBrush Tertiary = new SolidColorBrush(Color.Parse("#C7C7CC"));
    internal static readonly IBrush Star = new SolidColorBrush(Color.Parse("#FFB800"));

    private readonly CommandStore _commands;
    private readonly InventoryStore _inventory;
    private readonly ISshHost _host;

    public CommandCenterViewModel(CommandStore commands, InventoryStore inventory, ISshHost host)
    {
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentNullException.ThrowIfNull(inventory);
        ArgumentNullException.ThrowIfNull(host);
        _commands = commands;
        _inventory = inventory;
        _host = host;
        Tab = Tabs[0];
        _commands.Changed += (_, _) => Refresh();
        _commands.HistoryAdded += (_, entry) => AddHistoryRow(entry);
        _inventory.Changed += (_, _) => Refresh();
        Refresh();
    }

    public IReadOnlyList<SegmentOption> Tabs { get; } =
        [new("history", "Geçmiş"), new("favorites", "Favoriler"), new("templates", "Şablonlar"), new("rules", "Kritik kurallar")];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHistory), nameof(IsFavorites), nameof(IsTemplates), nameof(IsRules))]
    public partial SegmentOption Tab { get; set; }

    public bool IsHistory => Tab.Key == "history";

    public bool IsFavorites => Tab.Key == "favorites";

    public bool IsTemplates => Tab.Key == "templates";

    public bool IsRules => Tab.Key == "rules";

    public ObservableCollection<HistoryRow> History { get; } = [];

    public ObservableCollection<SavedCommandRow> Favorites { get; } = [];

    public ObservableCollection<SavedCommandRow> Templates { get; } = [];

    public IReadOnlyList<RuleRow> BuiltInRules { get; } = CriticalCommands.Rules.Select(r => new RuleRow(r.Name, r.Example)).ToList();

    public ObservableCollection<CriticalPattern> UserPatterns { get; } = [];

    public bool HasHistory => History.Count > 0;

    /// <summary>History of one server only (opened from that server); null shows all.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasServerFilter), nameof(ServerFilterLabel))]
    public partial Guid? ServerFilter { get; set; }

    public bool HasServerFilter => ServerFilter is not null;

    public string ServerFilterLabel => ServerFilter is { } id && _inventory.Find(id) is { } server ? $"Sunucu: {server.Name}" : "";

    partial void OnServerFilterChanged(Guid? value) => Refresh();

    [RelayCommand]
    private void ClearServerFilter() => ServerFilter = null;

    public bool HasFavorites => Favorites.Count > 0;

    public bool HasTemplates => Templates.Count > 0;

    [ObservableProperty]
    public partial string NewPattern { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPatternError))]
    public partial string PatternError { get; set; } = "";

    public bool HasPatternError => PatternError.Length > 0;

    private void Refresh()
    {
        var servers = _inventory.Snapshot.Servers.ToDictionary(s => s.Id);
        History.Clear();
        foreach (var entry in _commands.Library.History.Where(h => ServerFilter is null || h.ServerId == ServerFilter)) History.Add(Row(entry, servers));

        Favorites.Clear();
        foreach (var favorite in _commands.Favorites) Favorites.Add(new SavedCommandRow(favorite, ""));
        Templates.Clear();
        foreach (var template in _commands.Templates)
            Templates.Add(new SavedCommandRow(template, $"{CommandTemplate.Variables(template.Command).Count} değişken"));
        UserPatterns.Clear();
        foreach (var pattern in _commands.Library.Patterns) UserPatterns.Add(pattern);

        OnPropertyChanged(nameof(HasHistory));
        OnPropertyChanged(nameof(HasFavorites));
        OnPropertyChanged(nameof(HasTemplates));
    }

    private HistoryRow Row(CommandHistoryEntry entry, Dictionary<Guid, Server> servers)
    {
        var color = entry.ServerId is { } id && servers.TryGetValue(id, out var server)
            ? EnvironmentStyle.For(server.Environment).Color
            : EnvironmentStyle.Unspecified.Color;
        return new HistoryRow(entry, color, _commands.IsFavorite(entry.Command));
    }

    private void AddHistoryRow(CommandHistoryEntry entry)
    {
        if (ServerFilter is not null && entry.ServerId != ServerFilter) return;
        History.Insert(0, Row(entry, _inventory.Snapshot.Servers.ToDictionary(s => s.Id)));
        while (History.Count > CommandStore.HistoryLimit) History.RemoveAt(History.Count - 1);
        OnPropertyChanged(nameof(HasHistory));
    }

    /// <summary>Servers with an SSH endpoint, favorites first.</summary>
    private List<CommandTarget> Targets() =>
        _inventory.Snapshot.Servers
            .Where(s => s.Endpoints.Any(e => e.Protocol == EndpointProtocol.Ssh))
            .OrderByDescending(s => s.IsFavorite)
            .ThenBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(s => new CommandTarget(s, s.Endpoints.First(e => e.Protocol == EndpointProtocol.Ssh), EnvironmentStyle.For(s.Environment)))
            .ToList();

    /// <summary>Opens the run sheet; the target defaults to the given server or the most recently used one.</summary>
    public CommandRunViewModel OpenRun(string name, string command, Guid? serverId = null)
    {
        var targets = Targets();
        var preferred = serverId ?? _commands.Library.History.FirstOrDefault(h => h.Source == CommandSource.CommandCenter)?.ServerId;
        var run = new CommandRunViewModel(name, command, targets, targets.FirstOrDefault(t => t.Server.Id == preferred),
            RunAsync, AddFavoriteAsync, () => _host.ShowCommandSheet(null))
        {
            CheckCritical = _commands.Check,
        };
        _host.ShowCommandSheet(run);
        return run;
    }

    [RelayCommand]
    private void NewCommand() => OpenRun("Komut çalıştır", "");

    [RelayCommand]
    private void Rerun(HistoryRow? row)
    {
        if (row is not null) OpenRun("Tekrar çalıştır", row.Command, row.Entry.ServerId);
    }

    [RelayCommand]
    private void RunSaved(SavedCommandRow? row)
    {
        if (row is not null) OpenRun(row.Name, row.Text);
    }

    [RelayCommand]
    private async Task ToggleFavoriteAsync(HistoryRow? row)
    {
        if (row is not null) await _commands.ToggleFavoriteAsync(row.Command);
    }

    private async Task AddFavoriteAsync(string command)
    {
        if (_commands.IsFavorite(command))
        {
            _host.ShowToast("Bu komut zaten favorilerde");
            return;
        }
        await _commands.ToggleFavoriteAsync(command);
        _host.ShowToast("Favorilere eklendi");
    }

    [RelayCommand]
    private async Task DeleteSavedAsync(SavedCommandRow? row)
    {
        if (row is null) return;
        await _commands.DeleteCommandAsync(row.Command.Id);
        _host.ShowToast($"“{row.Name}” kaldırıldı");
    }

    [RelayCommand]
    private void NewTemplate() => OpenEditor(SavedCommandKind.Template, null);

    [RelayCommand]
    private void NewFavorite() => OpenEditor(SavedCommandKind.Favorite, null);

    [RelayCommand]
    private void EditSaved(SavedCommandRow? row)
    {
        if (row is not null) OpenEditor(row.Command.Kind, row.Command);
    }

    private void OpenEditor(SavedCommandKind kind, SavedCommand? existing) =>
        _host.ShowCommandSheet(new SavedCommandEditorViewModel(kind, existing, _commands.SaveCommandAsync, () => _host.ShowCommandSheet(null)));

    [RelayCommand]
    private async Task ClearHistoryAsync()
    {
        await _commands.ClearHistoryAsync();
        _host.ShowToast("Komut geçmişi temizlendi");
    }

    [RelayCommand]
    private async Task AddPatternAsync()
    {
        PatternError = "";
        if (!CriticalCommands.IsValidPattern(NewPattern))
        {
            PatternError = "Bir komut kalıbı yazın, ör. helm uninstall veya npm run deploy*";
            return;
        }
        try
        {
            await _commands.AddPatternAsync(NewPattern);
            NewPattern = "";
        }
        catch (InventoryConflictException ex)
        {
            PatternError = ex.Message;
        }
    }

    [RelayCommand]
    private async Task DeletePatternAsync(CriticalPattern? pattern)
    {
        if (pattern is not null) await _commands.DeletePatternAsync(pattern.Id);
    }

    /// <summary>
    /// Confirms critical commands on Production, resolves the login, runs over a separate exec
    /// channel and records the result (never the output) in history.
    /// </summary>
    internal async Task RunAsync(CommandRunViewModel run)
    {
        if (run.Target is not { } target || !run.TryRender(out var command)) return;
        var server = target.Server;

        var confirmed = false;
        if (target.IsProduction && _commands.Check(command) is { } match)
        {
            if (!await _host.ConfirmCriticalAsync(server.Name, command, match, isInteractive: false))
            {
                run.Error = "Onay verilmedi; komut çalıştırılmadı.";
                return;
            }
            confirmed = true;
        }

        if (await _host.ResolveSshLoginAsync(server, target.Endpoint) is not { } login) return;

        var token = run.Begin(command);
        SshCommandResult result;
        try
        {
            result = await Task.Run(() => SshCommandRunner.RunAsync(login.Target, login.Auth, _host.VerifyHostKeyAsync, command,
                run.AppendOutput, token), CancellationToken.None);
        }
        catch (SshSessionException ex)
        {
            run.Fail(ex.Message);
            return;
        }
        catch (OperationCanceledException)
        {
            run.Finish(new SshCommandResult(null, null, Cancelled: true)); // stopped while still connecting: nothing ran
            return;
        }

        run.Finish(result);
        await _commands.AddHistoryAsync(new CommandHistoryEntry(0, server.Id, server.Name, command, CommandSource.CommandCenter,
            result.ExitCode, confirmed, DateTimeOffset.Now));
    }
}
