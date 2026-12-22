using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerDesk.App.Presentation;
using ServerDesk.App.Services;
using ServerDesk.Core.Health;
using ServerDesk.Core.Inventory;
using ServerDesk.Core.Settings;

namespace ServerDesk.App.ViewModels;

public enum Page
{
    Dashboard,
    Servers,
    Detail,
    Terminal,
    Sftp,
    Databases,
    Containers,
    Commands,
}

public sealed record NavItem(Page Page, string Label, string Icon, string Shortcut);

public sealed record FavoriteItem(Guid Id, string Name, IBrush EnvironmentColor);

public sealed record GroupItem(Guid Id, string Name, int Count, Thickness Indent);

/// <summary>Window shell: sidebar, toolbar, page switching, lock screen, sheets and toasts.</summary>
public sealed partial class ShellViewModel : ObservableObject, IShellNavigator, ISshHost
{
    private readonly InventoryStore _store;
    private readonly RecentConnectionsService? _recent;
    private readonly DispatcherTimer _updateTimer = new() { Interval = TimeSpan.FromHours(6) };
    private readonly CommandStore _commands;
    private readonly HealthMonitor _health;
    private readonly UpdateService? _updates;
    private Velopack.UpdateInfo? _update;
    private bool _updateChecked;
    private readonly VaultService _vault;
    private readonly ClipboardService _clipboard;
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(2.6) };
    private Page _previousPage = Page.Servers;
    private bool _syncingNav;

    public ShellViewModel(InventoryStore store, VaultService vault, ClipboardService clipboard, CommandStore commands, HealthMonitor health,
        IKubeContextRepository kubeContexts, UpdateService? updates = null, RecentConnectionsService? recent = null,
        SettingsService? settings = null, bool autoLock = true)
    {
        _updates = updates;
        _recent = recent;
        Settings = settings ?? new SettingsService(new MemorySettingsRepository());
        Settings.Changed += (_, _) => ApplySettings();
        // IsDark follows the theme in use, including the system's when the setting is "Sistem".
        if (Application.Current is { } app)
        {
            IsDark = app.ActualThemeVariant == ThemeVariant.Dark;
            app.ActualThemeVariantChanged += (_, _) => IsDark = app.ActualThemeVariant == ThemeVariant.Dark;
        }
        if (autoLock) AutoLock = new AutoLockService(vault, () => Settings.Current);
        _updateTimer.Tick += (_, _) =>
        {
            if (!IsLocked && Settings.Current.UpdateChecks && _updates is { IsEnabled: true } && _update is null) _ = CheckForUpdateAsync();
        };
        _updateTimer.Start();
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentNullException.ThrowIfNull(health);
        _commands = commands;
        _health = health;
        ArgumentNullException.ThrowIfNull(vault);
        ArgumentNullException.ThrowIfNull(clipboard);
        _store = store;
        _vault = vault;
        _clipboard = clipboard;
        _vault.CredentialsChanged += (_, _) => UpdateVaultText();

        Lock = new LockViewModel(vault);
        Servers = new ServersViewModel(store, this, vault, health);
        Terminal = new TerminalViewModel(this);
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(HasSheet) or nameof(IsLocked))
                Terminal.IsObscured = HasSheet || IsLocked;
        };
        Dashboard = new DashboardViewModel(store, this, health, () => Terminal.OpenCount, recent);
        Terminal.Sessions.CollectionChanged += (_, _) =>
        {
            UpdateTitle();
            Dashboard.Refresh();
            ScheduleLayoutSave();
        };
        Terminal.LayoutChanged += (_, _) => ScheduleLayoutSave();
        _layoutSaveTimer.Tick += async (_, _) => await SaveLastLayoutAsync();
        Sftp = new SftpViewModel(store, this);
        Databases = new DatabasesViewModel(store, this, commands);
        Containers = new ContainersViewModel(new DockerViewModel(store, this, commands), new KubernetesViewModel(this, commands, kubeContexts));
        Sftp.Opened += (server, endpoint) => Record(server, endpoint, ConnectionKind.Sftp);
        Databases.Opened += (server, endpoint) => Record(server, endpoint, ConnectionKind.Database);
        Containers.Docker.Opened += (server, endpoint) => Record(server, endpoint, ConnectionKind.Docker);
        Commands = new CommandCenterViewModel(commands, store, this);

        _store.Changed += (_, _) => RefreshSidebar();
        _vault.StateChanged += (_, _) => OnVaultStateChanged();
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            Toast = null;
        };

        SelectedNav = NavItems[0];
        OnVaultStateChanged();
    }

    public LockViewModel Lock { get; }

    public ServersViewModel Servers { get; }

    public DashboardViewModel Dashboard { get; }

    public TerminalViewModel Terminal { get; }

    /// <summary>Connection prompts (host key, one-time login) take precedence over other sheets.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSheet), nameof(ActiveSheet))]
    public partial object? Prompt { get; private set; }

    partial void OnPromptChanged(object? value) => (value as HostKeyPromptViewModel)?.Shown();

    public SftpViewModel Sftp { get; }

    public DatabasesViewModel Databases { get; }

    public ContainersViewModel Containers { get; }

    public CommandCenterViewModel Commands { get; }

    public IReadOnlyList<NavItem> NavItems { get; } =
    [
        new(Page.Dashboard, "Dashboard", "space_dashboard", "1"),
        new(Page.Servers, "Sunucular", "dns", "2"),
        new(Page.Terminal, "Terminal", "terminal", "3"),
        new(Page.Sftp, "SFTP", "folder_open", "4"),
        new(Page.Databases, "Databases", "database", "5"),
        new(Page.Containers, "Containers", "deployed_code", "6"),
        new(Page.Commands, "Komutlar", "keyboard_command_key", "7"),
    ];

    public ObservableCollection<FavoriteItem> Favorites { get; } = [];

    public ObservableCollection<GroupItem> Groups { get; } = [];

    [ObservableProperty]
    public partial NavItem? SelectedNav { get; set; }

    [ObservableProperty]
    public partial GroupItem? SelectedGroup { get; set; }

    [ObservableProperty]
    public partial Page CurrentPage { get; private set; }

    [ObservableProperty]
    public partial object? CurrentContent { get; private set; }

    [ObservableProperty]
    public partial string Title { get; private set; } = "";

    [ObservableProperty]
    public partial string Subtitle { get; private set; } = "";

    [ObservableProperty]
    public partial bool ShowBack { get; private set; }

    [ObservableProperty]
    public partial string Query { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SidebarWidth), nameof(ToolbarLeadingInset))]
    public partial bool IsSidebarOpen { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ThemeIcon))]
    public partial bool IsDark { get; private set; }

    [ObservableProperty]
    public partial bool IsLocked { get; private set; } = true;

    [ObservableProperty]
    public partial string VaultText { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSheet), nameof(ActiveSheet))]
    public partial ServerEditorViewModel? Editor { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSheet), nameof(ActiveSheet))]
    public partial QuickConnectViewModel? QuickConnectSheet { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSheet), nameof(ActiveSheet))]
    public partial CredentialsViewModel? CredentialsSheet { get; private set; }

    public object? ActiveSheet => Prompt ?? (object?)Editor ?? (object?)QuickConnectSheet ?? (object?)CredentialsSheet ?? (object?)WorkspaceSheet ?? CommandSheet;

    /// <summary>Set by the window: opens a file picker and returns the chosen key file's text.</summary>
    public Func<Task<string?>> KeyFilePicker { get; set; } = () => Task.FromResult<string?>(null);

    private List<CredentialOption> CredentialOptions() =>
        _vault.Credentials.Select(c => new CredentialOption(c.Id, _vault.DisplayName(c))).ToList();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasToast))]
    public partial string? Toast { get; private set; }

    public bool HasSheet => ActiveSheet is not null;

    public bool HasToast => Toast is not null;

    public double SidebarWidth => IsSidebarOpen ? 232 : 0;

    /// <summary>Space for the macOS traffic lights, which sit in the sidebar header or, when it is hidden, the toolbar.</summary>
    public static double TrafficLightsInset => OperatingSystem.IsMacOS() ? 70 : 0;

    /// <summary>Toolbar padding that keeps the Windows caption buttons (top right) clear.</summary>
    public static Thickness ToolbarPadding => new(16, 0, OperatingSystem.IsWindows() ? 150 : 12, 0);

    public Thickness ToolbarLeadingInset => new(IsSidebarOpen ? 0 : TrafficLightsInset, 0, 0, 0);

    public string ThemeIcon => IsDark ? "light_mode" : "dark_mode";

    /// <summary>Loads the inventory; called once the window is up.</summary>
    public async Task InitializeAsync()
    {
        await Settings.LoadAsync();
        await _store.ReloadAsync();
        await _commands.ReloadAsync();
        await _health.LoadAsync();
        if (_recent is not null) await _recent.LoadAsync();
        Go(Page.Dashboard);
    }

    partial void OnSelectedNavChanged(NavItem? value)
    {
        if (!_syncingNav && value is not null && value.Page != CurrentPage) Go(value.Page);
    }

    /// <summary>Highlights the sidebar entry for a page without navigating again.</summary>
    private void SyncNav(Page page)
    {
        _syncingNav = true;
        SelectedNav = NavItems.FirstOrDefault(n => n.Page == (page == Page.Detail ? Page.Servers : page));
        _syncingNav = false;
    }

    partial void OnSelectedGroupChanged(GroupItem? value)
    {
        if (value is null) return;
        Servers.GroupFilter = value.Id;
        Go(Page.Servers, keepGroupFilter: true);
    }

    partial void OnQueryChanged(string value)
    {
        Servers.Query = value;
        if (value.Length > 0 && CurrentPage != Page.Servers) Go(Page.Servers, keepGroupFilter: true);
    }

    public void Go(Page page, bool keepGroupFilter = false)
    {
        if (page == Page.Servers && !keepGroupFilter) Servers.GroupFilter = null;
        if (page != Page.Detail) _previousPage = page;
        if (page != Page.Servers || !keepGroupFilter) SelectedGroup = null;

        CurrentPage = page;
        CurrentContent = page switch
        {
            Page.Dashboard => Dashboard,
            Page.Servers => Servers,
            Page.Terminal => Terminal,
            Page.Sftp => Sftp,
            Page.Databases => Databases,
            Page.Containers => Containers,
            Page.Commands => Commands,
            _ => CurrentContent,
        };
        SyncNav(page);
        UpdateTitle();
    }

    public void OpenDetail(Guid serverId)
    {
        CurrentContent = new ServerDetailViewModel(_store, this, serverId, _vault, _health);
        CurrentPage = Page.Detail;
        SyncNav(Page.Detail);
        Servers.Select(serverId);
        UpdateTitle();
    }

    public void OpenEditor(Server? server) => OpenEditor(server, template: null);

    private void OpenEditor(Server? server, Server? template) =>
        Editor = new ServerEditorViewModel(_store, server, saved =>
        {
            var wasNew = server is null;
            Editor = null;
            if (saved is not null)
            {
                ShowToast(wasNew ? $"{saved.Name} envantere eklendi" : $"{saved.Name} kaydedildi");
                Servers.Select(saved.Id);
            }
            UpdateTitle(); // a deleted server: DeleteServersAsync has shown the toast and left its page
        }, template, CredentialOptions(), deleteServer: s => DeleteServersAsync([s]));

    public void OpenSftp(Guid serverId)
    {
        Sftp.Select(serverId);
        Go(Page.Sftp);
    }

    public void ShowToast(string message)
    {
        Toast = message;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void UpdateTitle()
    {
        (Title, Subtitle) = CurrentPage switch
        {
            Page.Dashboard => ("Dashboard", $"{_store.Snapshot.Servers.Count} sunucu · {Terminal.OpenCount} açık oturum"),
            Page.Servers => ("Sunucular", Servers.HasGroupFilter ? $"Grup: {Servers.GroupFilterLabel}" : "Envanter"),
            Page.Detail when CurrentContent is ServerDetailViewModel { Row: { } row } =>
                (row.Name, $"{row.Environment.Name} · {row.GroupText}"),
            Page.Terminal => ("Terminal", Terminal.OpenCount == 0 ? "Açık oturum yok" : $"{Terminal.OpenCount} açık oturum"),
            Page.Sftp => ("SFTP", Sftp.SelectedTarget is { } sftp ? $"{sftp.Server.Name} · dosya aktarımı" : "Dosya aktarımı"),
            Page.Databases => ("Databases", "MSSQL · PostgreSQL · MySQL"),
            Page.Containers => ("Containers", "Kubernetes · Docker"),
            Page.Commands => ("Komut Merkezi", "Geçmiş · favoriler · şablonlar"),
            _ => (Title, Subtitle),
        };
        ShowBack = CurrentPage == Page.Detail;
    }

    private void RefreshSidebar()
    {
        RefreshWorkspaces();
        Favorites.Clear();
        foreach (var server in _store.Snapshot.Servers.Where(s => s.IsFavorite).OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).Take(7))
            Favorites.Add(new FavoriteItem(server.Id, server.Name, EnvironmentStyle.For(server.Environment).Color));

        var selected = SelectedGroup?.Id;
        Groups.Clear();
        var groups = _store.Snapshot.Groups;
        var counts = _store.Snapshot.Servers.Where(s => s.GroupId is not null).GroupBy(s => s.GroupId!.Value).ToDictionary(g => g.Key, g => g.Count());
        void Add(Guid? parent, int depth)
        {
            foreach (var group in groups.Where(g => g.ParentId == parent).OrderBy(g => g.SortOrder).ThenBy(g => g.Name, StringComparer.CurrentCulture))
            {
                var total = Descendants(group.Id).Sum(id => counts.GetValueOrDefault(id));
                Groups.Add(new GroupItem(group.Id, group.Name, total, new Thickness(depth * 14, 0, 0, 0)));
                Add(group.Id, depth + 1);
            }
        }
        IEnumerable<Guid> Descendants(Guid id) => groups.Where(g => g.ParentId == id).SelectMany(g => Descendants(g.Id)).Prepend(id);
        Add(null, 0);
        SelectedGroup = Groups.FirstOrDefault(g => g.Id == selected);
        UpdateVaultText();
        UpdateTitle();
    }

    private void OnVaultStateChanged()
    {
        IsLocked = !_vault.IsUnlocked;
        if (IsLocked)
        {
            Editor = null;
            QuickConnectSheet = null;
            CredentialsSheet = null;
            WorkspaceSheet = null;
            RestoreOffer = null;
            CloseCommandSheet();
            Sftp.Disconnect();
            _ = Databases.DisconnectAsync();
            Containers.Docker.Disconnect();
            Containers.Kubernetes.Disconnect();
            _health.Stop();
            foreach (var pending in _prompts.ToList()) pending.Cancel();
            _prompts.Clear();
            Prompt = null;
            _ = _clipboard.ClearIfOwnedAsync();
            Lock.Reset();
            Lock.Notice = AutoLock?.LastReason ?? "";
        }
        else
        {
            Lock.Notice = "";
            _health.Start();
            if (!_updateChecked && Settings.Current.UpdateChecks && _updates is { IsEnabled: true })
            {
                _updateChecked = true;
                _ = CheckForUpdateAsync();
            }
        }
        if (!IsLocked && !_restoreOffered && Terminal.Sessions.Count == 0 && _store.LastLayout is { Items.Count: > 0 } last)
        {
            // Offer once per launch; connections only open when the user accepts.
            _restoreOffered = true;
            RestoreOffer = $"Son çalışma düzeni: {last.Items.Count} oturum{(last.IsSplit ? ", bölünmüş görünüm" : "")}";
        }
        UpdateVaultText();
    }

    private void UpdateVaultText() => VaultText = Views.KeyHint.Localize($"{_vault.CredentialCount} kimlik · ⌘L ile kilitle");

    [RelayCommand]
    private void ToggleSidebar() => IsSidebarOpen = !IsSidebarOpen;

    [RelayCommand]
    private void ToggleTheme() => _ = Settings.UpdateAsync(s => s with { Theme = IsDark ? ThemeChoice.Light : ThemeChoice.Dark });

    [RelayCommand]
    private void LockNow() => _vault.Lock();

    [RelayCommand]
    private void GoBack() => Go(_previousPage, keepGroupFilter: true);

    [RelayCommand]
    private void GoTo(Page page) => Go(page);

    [RelayCommand]
    private void OpenFavorite(FavoriteItem? item)
    {
        if (item is not null) OpenDetail(item.Id);
    }

    [RelayCommand]
    private void AddServer() => OpenEditor(null);

    [RelayCommand]
    private void QuickConnect()
    {
        Editor = null;
        QuickConnectSheet = new QuickConnectViewModel(
            target =>
            {
                QuickConnectSheet = null;
                OpenEditor(null, target);
            },
            ShowToast,
            () => QuickConnectSheet = null,
            CredentialOptions(),
            id => _vault.Find(id)?.Username,
            async (server, user) =>
            {
                QuickConnectSheet = null;
                await ConnectAsync(server, server.Endpoints[0], user);
            })
        {
            Recent = Dashboard.Recent.Take(5).ToList(),
            OpenRecent = item =>
            {
                QuickConnectSheet = null;
                _ = OpenRecentAsync(item.Connection);
            },
        };
    }

    public Task ConnectAsync(Server server, ServerEndpoint? endpoint = null) => ConnectAsync(server, endpoint, userOverride: null);

    private async Task ConnectAsync(Server server, ServerEndpoint? endpoint, string? userOverride)
    {
        if (endpoint is not null && Core.Databases.DbSql.EngineOf(endpoint.Protocol) is not null)
        {
            Databases.Select(server.Id, endpoint.Id);
            Go(Page.Databases);
            return;
        }
        if (await CreateSessionAsync(server, endpoint, userOverride) is not { } session) return;
        Terminal.Open(session);
        Go(Page.Terminal);
        Record(session.ServerId, session.EndpointId, session is RdpSessionViewModel ? ConnectionKind.Rdp : ConnectionKind.Ssh);
    }

    private void Record(Guid serverId, Guid? endpointId, ConnectionKind kind)
    {
        if (_recent is not null) _ = _recent.RecordAsync(serverId, endpointId, kind);
    }

    public async Task OpenRecentAsync(RecentConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (_store.Find(connection.ServerId) is not { } server) return;
        var endpoint = server.Endpoints.FirstOrDefault(e => e.Id == connection.EndpointId);
        switch (connection.Kind)
        {
            case ConnectionKind.Sftp:
                OpenSftp(server.Id);
                break;
            case ConnectionKind.Docker:
                OpenDocker(server.Id);
                break;
            case ConnectionKind.Database when endpoint is null:
                OpenDatabase(server.Id);
                break;
            default:
                await ConnectAsync(server, endpoint);
                break;
        }
    }

    // --- Settings ------------------------------------------------------------------------------

    public SettingsService Settings { get; }

    /// <summary>Null in UI tests, where a screen lock on the test machine must not lock the vault.</summary>
    public AutoLockService? AutoLock { get; }

    /// <summary>Font size of every terminal tab (Ayarlar › Terminal).</summary>
    public double TerminalFontSize => Settings.Current.TerminalFontSize;

    /// <summary>Keyboard or mouse use in the window or a terminal: postpones the auto-lock.</summary>
    public void NoteActivity() => AutoLock?.NoteActivity();

    public string AppVersion => _updates?.CurrentVersion ?? typeof(ShellViewModel).Assembly.GetName().Version?.ToString(3) ?? "";

    public bool CanUpdate => _updates is { IsEnabled: true };

    private void ApplySettings()
    {
        var settings = Settings.Current;
        if (Application.Current is { } app)
        {
            app.RequestedThemeVariant = settings.Theme switch
            {
                ThemeChoice.Light => ThemeVariant.Light,
                ThemeChoice.Dark => ThemeVariant.Dark,
                _ => ThemeVariant.Default,
            };
            IsDark = app.ActualThemeVariant == ThemeVariant.Dark;
        }
        _health.ScanInterval = settings.HealthIntervalMinutes > 0 ? TimeSpan.FromMinutes(settings.HealthIntervalMinutes) : null;
        OnPropertyChanged(nameof(TerminalFontSize));
    }

    /// <summary>⌘, : the settings sheet; changes apply and are stored at once.</summary>
    [RelayCommand]
    private Task<bool> OpenSettingsAsync() =>
        _prompts.OfType<SettingsViewModel>().FirstOrDefault() is { } open ? open.Result : PromptAsync(new SettingsViewModel(this));

    /// <summary>"Şimdi denetle": checks the feed and says what it found.</summary>
    public async Task CheckForUpdatesNowAsync()
    {
        if (_updates is not { IsEnabled: true }) return;
        await CheckForUpdateAsync();
        if (_update is not null) return;
        ShowToast(_updates.LastCheckError is { } error ? $"Güncelleme denetlenemedi: {error}" : $"ServerDesk güncel ({AppVersion})");
    }

    // --- Import / export -------------------------------------------------------------------------

    /// <summary>Set by the window: asks for a text file to open and returns its name and text, or null.</summary>
    public Func<string, Task<(string Name, string Text)?>> OpenTextFile { get; set; } = _ => Task.FromResult<(string, string)?>(null);

    /// <summary>Set by the window: asks where to save the text (suggested file name) and returns the chosen name, or null.</summary>
    public Func<string, string, Task<string?>> SaveTextFile { get; set; } = (_, _) => Task.FromResult<string?>(null);

    /// <summary>~/.ssh/config of this user; a file picker when there is none.</summary>
    [RelayCommand]
    private async Task ImportSshConfigAsync()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "config");
        (string Name, string Text)? file;
        try
        {
            file = File.Exists(path) ? (path, await File.ReadAllTextAsync(path)) : await OpenTextFile("SSH yapılandırma dosyasını seçin");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowToast($"SSH yapılandırması okunamadı: {ex.Message}");
            return;
        }
        if (file is not { } f) return;
        await PreviewImportAsync("SSH config'ten içe aktar", f.Name, SshConfigParser.Parse(f.Text), sourceGroups: false);
    }

    [RelayCommand]
    private async Task ImportCsvAsync()
    {
        if (await OpenTextFile("Sunucu listesi (CSV) seçin") is not { } file) return;
        await PreviewImportAsync("CSV'den içe aktar", file.Name, ServerCsv.Parse(file.Text), sourceGroups: true);
    }

    [RelayCommand]
    private async Task ExportCsvAsync()
    {
        var servers = _store.Snapshot.Servers.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        var tags = _store.Snapshot.Tags.ToDictionary(t => t.Id, t => t.Name);
        IReadOnlyList<string> GroupPath(Guid? id) => _store.Search.GroupPath(id).Split(" › ", StringSplitOptions.RemoveEmptyEntries);
        // The BOM lets spreadsheets read Turkish characters as UTF-8.
        var text = "\uFEFF" + ServerCsv.Write(servers, GroupPath, id => tags.GetValueOrDefault(id));
        if (await SaveTextFile($"serverdesk-sunucular-{DateTime.Now:yyyy-MM-dd}.csv", text) is { } name)
            ShowToast($"{servers.Count} sunucu dışa aktarıldı: {Path.GetFileName(name)}");
    }

    [RelayCommand]
    private async Task SaveCsvTemplateAsync()
    {
        if (await SaveTextFile("serverdesk-ornek.csv", "\uFEFF" + ServerCsv.Template) is { } name)
            ShowToast($"Örnek CSV kaydedildi: {Path.GetFileName(name)}");
    }

    /// <summary>Shows the preview; imports what the user confirms.</summary>
    public async Task PreviewImportAsync(string title, string source, ImportResult result, bool sourceGroups)
    {
        var rows = result.Candidates.Select(c => new ImportRow(c,
            _store.Snapshot.Servers.Any(s => string.Equals(s.Name, c.Name, StringComparison.OrdinalIgnoreCase)),
            c.GroupPath.Count > 0 ? string.Join(" › ", c.GroupPath) : "Grupsuz",
            c.User is { Length: > 0 } user
                ? ProfileFor(user) is { } profile ? $"Profil: {_vault.DisplayName(profile)}" : $"{user}: bağlanırken sorulur"
                : null)).ToList();
        IReadOnlyList<ImportGroupChoice> groups =
        [
            new(null, sourceGroups ? "Dosyadaki gruplar" : "Grupsuz", FromSource: true),
            .. GroupChoices().Where(g => g.Id is not null).Select(g => new ImportGroupChoice(g.Id, g.Label, FromSource: false)),
        ];
        await PromptAsync(new ImportViewModel(title, source, result, rows, groups, async (chosen, update, group) =>
        {
            var (added, updated, skipped) = await _store.ImportAsync(chosen, update, group, ProfileFor);
            var summary = $"{added} sunucu eklendi" + (updated > 0 ? $", {updated} güncellendi" : "") + (skipped > 0 ? $", {skipped} atlandı" : "");
            ShowToast(summary);
            return summary;
        }));
    }

    /// <summary>The vault profile with this user name (ordinal), for ~/.ssh/config imports.</summary>
    private Guid? ProfileFor(string user) => _vault.Credentials.FirstOrDefault(c => string.Equals(c.Username, user, StringComparison.Ordinal))?.Id;

    // --- Keyboard ------------------------------------------------------------------------------

    /// <summary>⌘/: the shortcut list.</summary>
    public Task ShowShortcutsAsync() =>
        _prompts.OfType<ShortcutsViewModel>().Any() ? Task.CompletedTask : PromptAsync(new ShortcutsViewModel(OperatingSystem.IsMacOS()));

    /// <summary>⌘W: closes the active terminal tab after a confirmation (the user's choice: always ask).</summary>
    public async Task CloseActiveTabAsync()
    {
        if (CurrentPage != Page.Terminal || Terminal.Active is not { } session) return;
        if (!await PromptAsync(new CriticalConfirmViewModel(session.Title, $"“{session.Title}” oturumu kapatılsın mı?", session.Title,
                "Kapat", requireTyping: false, lead: "Bağlantı kesilir; terminalde çalışan komutlar sonlanabilir.")))
            return;
        if (Terminal.Sessions.Contains(session)) Terminal.CloseCommand.Execute(session);
    }

    /// <summary>⌘T: another tab to the active tab's server and endpoint; Quick Connect when there is none.</summary>
    public async Task NewTabAsync()
    {
        if (CurrentPage == Page.Terminal && Terminal.Active is { } session && _store.Find(session.ServerId) is { } server)
        {
            await ConnectAsync(server, server.Endpoints.FirstOrDefault(e => e.Id == session.EndpointId));
            return;
        }
        QuickConnect();
    }

    /// <summary>Ctrl+Tab / ⌘⇧]: the next (or previous) terminal tab, wrapping around.</summary>
    public void SelectTab(int step)
    {
        if (CurrentPage != Page.Terminal || Terminal.Sessions.Count < 2) return;
        var index = Terminal.Active is { } active ? Terminal.Sessions.IndexOf(active) : 0;
        var count = Terminal.Sessions.Count;
        Terminal.Active = Terminal.Sessions[((index + step) % count + count) % count];
    }

    /// <summary>⌘D: side by side.</summary>
    public void ToggleSplit()
    {
        if (CurrentPage == Page.Terminal && Terminal.Sessions.Count > 1) Terminal.ToggleSplitCommand.Execute(null);
    }

    /// <summary>F2: the selected group in the sidebar, else the selected server on the Servers page.</summary>
    public Task RenameSelectionAsync(bool groupFocused)
    {
        if (groupFocused && SelectedGroup is { } group) return RenameGroupCommand.ExecuteAsync(group);
        if (CurrentPage == Page.Servers && Servers.HasSingleSelection && Servers.SelectedRow is { } row) OpenEditor(row.Server);
        return Task.CompletedTask;
    }

    /// <summary>Containers › Docker on the server, connected.</summary>
    public void OpenDocker(Guid serverId)
    {
        Containers.Mode = Containers.Modes[1];
        Containers.Docker.Select(serverId);
        Go(Page.Containers);
    }

    /// <summary>Databases on the server's first database endpoint.</summary>
    public void OpenDatabase(Guid serverId)
    {
        if (_store.Find(serverId) is not { } server) return;
        if (server.Endpoints.FirstOrDefault(e => Core.Databases.DbSql.EngineOf(e.Protocol) is not null) is not { } endpoint)
        {
            ShowToast($"{server.Name} için veritabanı bağlantısı tanımlı değil.");
            return;
        }
        Databases.Select(serverId, endpoint.Id);
        Go(Page.Databases);
    }

    /// <summary>Command Center with the history of the server; <paramref name="run"/> also opens the run sheet on it.</summary>
    public void OpenCommands(Guid serverId, bool run)
    {
        Commands.ServerFilter = serverId;
        Commands.Tab = Commands.Tabs[0];
        Go(Page.Commands);
        if (run) Commands.OpenRun("Komut çalıştır", "", serverId);
    }

    public async Task CheckHealthAsync(Guid serverId)
    {
        if (_store.Find(serverId) is not { } server) return;
        ShowToast($"{server.Name} denetleniyor…");
        if (await _health.CheckAsync(server) is { } sample)
            ShowToast($"{server.Name}: {HealthRules.Issue(sample) ?? "sorun yok"}");
        else
            ShowToast("Kasa kilitli ya da kontrol zaten sürüyor.");
    }

    public async Task CopyAddressAsync(Guid serverId)
    {
        if (_store.Find(serverId) is not { } server) return;
        await _clipboard.CopyTextAsync(server.Host);
        ShowToast($"{server.Host} kopyalandı");
    }

    /// <summary>
    /// Builds an SSH or RDP tab: credentials from the endpoint's vault profile, a one-time prompt for
    /// anything missing; the host key or certificate is checked against the vault when it connects.
    /// Returns null when the user cancels or the endpoint cannot be opened here.
    /// </summary>
    private async Task<SessionViewModel?> CreateSessionAsync(Server server, ServerEndpoint? endpoint, string? userOverride,
        string? initialCommand = null, string? title = null)
    {
        ArgumentNullException.ThrowIfNull(server);
        endpoint ??= server.Endpoints.FirstOrDefault(e => e.Protocol == EndpointProtocol.Ssh) ?? (server.Endpoints.Count > 0 ? server.Endpoints[0] : null);
        if (endpoint is null)
        {
            ShowToast($"{server.Name} için bağlantı tanımlı değil.");
            return null;
        }
        if (endpoint.Protocol is not (EndpointProtocol.Ssh or EndpointProtocol.Rdp))
        {
            ShowToast($"{Presentation.OsText.ProtocolName(endpoint.Protocol)} bağlantıları Veritabanları ekranında açılır.");
            return null;
        }

        var isRdp = endpoint.Protocol == EndpointProtocol.Rdp;
        if (await ResolveLoginAsync(server, endpoint, userOverride) is not { } login) return null;

        var isSaved = server.Id != Guid.Empty;
        if (isRdp)
        {
            return new RdpSessionViewModel(isSaved ? server.Name : server.Host, server.Environment, isSaved, server.Host,
                endpoint.Port, login.User, login.Password ?? "", VerifyCertificateAsync, SaveSessionToInventory)
            {
                ServerId = server.Id,
                EndpointId = endpoint.Id,
            };
        }

        return new TerminalSessionViewModel(title ?? (isSaved ? server.Name : server.Host), server.Environment, isSaved,
            new Infrastructure.Ssh.SshTarget(server.Host, endpoint.Port, login.User), login.ToSshAuth(), VerifyHostKeyAsync, SaveSessionToInventory)
        {
            ServerId = server.Id,
            EndpointId = endpoint.Id,
            InputGuard = GuardTerminalInputAsync,
            InitialCommand = initialCommand,
        };
    }

    private sealed record Login(string User, string? Password, string? PrivateKey, string? Passphrase)
    {
        public Infrastructure.Ssh.SshAuth ToSshAuth() => PrivateKey is not null
            ? new Infrastructure.Ssh.SshAuth(null, PrivateKey, Passphrase)
            : new Infrastructure.Ssh.SshAuth(Password, null, null);
    }

    /// <summary>
    /// Credentials from the endpoint's vault profile; anything missing is asked once (not stored).
    /// RDP signs in with a password, so a key profile only counts for SSH. Null when cancelled.
    /// </summary>
    private async Task<Login?> ResolveLoginAsync(Server server, ServerEndpoint endpoint, string? userOverride)
    {
        var isRdp = endpoint.Protocol == EndpointProtocol.Rdp;
        var credential = endpoint.CredentialId is { } id ? _vault.Find(id) : null;
        var user = userOverride ?? credential?.Username;
        var password = credential?.Password;
        // Only SSH signs in with a key; RDP and databases need a password.
        var key = endpoint.Protocol == EndpointProtocol.Ssh && credential?.Kind == Core.Vault.CredentialKind.SshKey ? credential.PrivateKey : null;
        var needPassword = key is null && string.IsNullOrEmpty(password);
        if (needPassword || string.IsNullOrEmpty(user))
        {
            var address = endpoint.Port is 22 or 3389 ? server.Host : $"{server.Host}:{endpoint.Port}";
            Editor = null;
            var answer = await PromptAsync(new CredentialPromptViewModel(address, user, needPassword));
            if (answer is not { } login) return null;
            user = login.User;
            if (needPassword) password = login.Password;
        }
        return new Login(user!, password, key, key is null ? null : credential!.Passphrase);
    }

    async Task<PasswordLogin?> ISshHost.ResolvePasswordLoginAsync(Server server, ServerEndpoint endpoint) =>
        await ResolveLoginAsync(server, endpoint, userOverride: null) is { Password: { } password } login ? new PasswordLogin(login.User, password) : null;

    async Task<SshLogin?> ISshHost.ResolveSshLoginAsync(Server server, ServerEndpoint endpoint) =>
        await ResolveLoginAsync(server, endpoint, userOverride: null) is { } login
            ? new SshLogin(new Infrastructure.Ssh.SshTarget(server.Host, endpoint.Port, login.User), login.ToSshAuth())
            : null;

    Task<bool> ISshHost.VerifyHostKeyAsync(Infrastructure.Ssh.SshHostKey key) => VerifyHostKeyAsync(key);

    public void OpenSession(TerminalSessionViewModel session)
    {
        ArgumentNullException.ThrowIfNull(session);
        session.InputGuard ??= GuardTerminalInputAsync;
        Terminal.Open(session);
        Go(Page.Terminal);
    }

    public async Task OpenTerminalAsync(Server server, ServerEndpoint endpoint, string command, string title)
    {
        if (await CreateSessionAsync(server, endpoint, null, command, title) is not { } session) return;
        Terminal.Open(session);
        Go(Page.Terminal);
    }

    Task<bool> ISshHost.VerifyCertificateAsync(string host, int port, string fingerprint, string subject) =>
        VerifyTrustAsync(host, port, "x509-sha256", fingerprint, isCertificate: true, subject);

    public Task<bool> ConfirmCriticalAsync(string serverName, string command, Core.Commands.CriticalMatch match, bool isInteractive) =>
        PromptAsync(new CriticalConfirmViewModel(serverName, command, match, isInteractive));

    /// <summary>Open questions; the last one is on screen and the others come back when it is answered.</summary>
    private readonly List<IPrompt> _prompts = [];

    /// <summary>
    /// Shows a question and waits for its answer. Several connections may ask at once (restoring a
    /// workspace), and every one of them must get its answer. A trust question on screen is not
    /// covered by a new one, so a click meant for one server never answers for another.
    /// </summary>
    public async Task<T> PromptAsync<T>(IPrompt<T> prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        if (_prompts is [.., HostKeyPromptViewModel]) _prompts.Insert(_prompts.Count - 1, prompt);
        else _prompts.Add(prompt);
        Prompt = _prompts[^1];
        try
        {
            return await prompt.Result;
        }
        finally
        {
            ClosePrompt(prompt);
        }
    }

    private void ClosePrompt(IPrompt prompt)
    {
        _prompts.Remove(prompt);
        Prompt = _prompts.Count > 0 ? _prompts[^1] : null;
    }

    /// <summary>Command Center sheets: run, favorite/template editor.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSheet), nameof(ActiveSheet))]
    public partial object? CommandSheet { get; private set; }

    public void ShowCommandSheet(object? sheet)
    {
        if (sheet is not null)
        {
            Editor = null;
            QuickConnectSheet = null;
            CredentialsSheet = null;
            WorkspaceSheet = null;
        }
        CommandSheet = sheet;
    }

    /// <summary>Closing a run sheet stops its command.</summary>
    private void CloseCommandSheet()
    {
        if (CommandSheet is CommandRunViewModel run) run.Close();
        CommandSheet = null;
    }

    /// <summary>
    /// Enter in an interactive terminal (or a multi-line paste): records the line as interactive
    /// history and, on Production, asks before sending a critical command. Best effort only: the
    /// line is read from the screen, so aliases, scripts and full-screen programs get through.
    /// Returns whether to send the input.
    /// </summary>
    internal async Task<bool> GuardTerminalInputAsync(TerminalSessionViewModel session, string text, bool isPaste)
    {
        var lines = text.Split('\r', '\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var confirmed = false;
        if (session.IsProduction && lines.Select(l => _commands.Check(l)).FirstOrDefault(m => m is not null) is { } match)
        {
            if (!await ConfirmCriticalAsync(session.Title, string.Join("\n", lines), match, isInteractive: true)) return false;
            confirmed = true;
        }

        // Lines typed with a leading space stay out of history, as with HISTCONTROL=ignorespace.
        // Not awaited: Enter must reach the server before any keys typed after it.
        if (!isPaste && lines.Count == 1 && !text.StartsWith(' '))
            _ = RecordInteractiveAsync(session, lines[0], confirmed);
        return true;
    }

    private async Task RecordInteractiveAsync(TerminalSessionViewModel session, string line, bool confirmed)
    {
        try
        {
            await _commands.AddHistoryAsync(new Core.Commands.CommandHistoryEntry(0, session.ServerId == Guid.Empty ? null : session.ServerId,
                session.Title, line, Core.Commands.CommandSource.Interactive, null, confirmed, DateTimeOffset.Now));
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            // History is a convenience; never break the terminal on it.
        }
    }

    // --- Workspaces ------------------------------------------------------------------------------

    public ObservableCollection<WorkspaceListItem> Workspaces { get; } = [];

    /// <summary>Shown after unlocking when a last layout exists (design: restore offer).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRestoreOffer))]
    public partial string? RestoreOffer { get; private set; }

    public bool HasRestoreOffer => RestoreOffer is not null;

    private bool _restoreOffered;
    private readonly DispatcherTimer _layoutSaveTimer = new() { Interval = TimeSpan.FromSeconds(1.5) };

    /// <summary>The open sessions that belong to the inventory, as workspace items.</summary>
    private Workspace CaptureWorkspace(Guid id, string name, string? description, WorkspaceKind kind)
    {
        var items = Terminal.Sessions
            .Where(s => s.ServerId != Guid.Empty && s is not TerminalSessionViewModel { InitialCommand: not null })
            .Select(s => new WorkspaceItem(s.ServerId, s.EndpointId, Terminal.IsSplit && s == Terminal.Secondary ? 1 : 0, s == Terminal.Active, s.WorkspaceOptions))
            .ToList();
        return new Workspace(id, name, description, kind, Terminal.IsSplit && items.Any(i => i.Pane == 1), items, DateTimeOffset.Now);
    }

    [RelayCommand]
    private void SaveWorkspace()
    {
        var saved = Terminal.Sessions.Count(s => s.ServerId != Guid.Empty);
        Editor = null;
        QuickConnectSheet = null;
        CredentialsSheet = null;
        WorkspaceSheet = new WorkspaceSaveViewModel(_store, saved, Terminal.Sessions.Count - saved,
            (name, description) => CaptureWorkspace(Guid.NewGuid(), name, description, WorkspaceKind.User),
            workspace =>
            {
                WorkspaceSheet = null;
                if (workspace is not null) ShowToast($"“{workspace.Name}” kaydedildi");
            });
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSheet), nameof(ActiveSheet))]
    public partial WorkspaceSaveViewModel? WorkspaceSheet { get; private set; }

    [RelayCommand]
    private async Task RestoreWorkspaceAsync(WorkspaceListItem? item)
    {
        if (item is not null && _store.Snapshot.Workspaces.FirstOrDefault(w => w.Id == item.Id) is { } workspace)
            await RestoreAsync(workspace);
    }

    [RelayCommand]
    private async Task DeleteWorkspaceAsync(WorkspaceListItem? item)
    {
        if (item is null) return;
        await _store.DeleteWorkspaceAsync(item.Id);
        ShowToast($"“{item.Name}” silindi");
    }

    [RelayCommand]
    private async Task RenameWorkspaceAsync(WorkspaceListItem? item)
    {
        if (item is null) return;
        var name = await PromptAsync(new NamePromptViewModel($"“{item.Name}” yeniden adlandır", "Kaydet", item.Name, n =>
            n.Trim().Length == 0 ? "Bir ad girin."
            : _store.UserWorkspaces.Any(w => w.Id != item.Id && string.Equals(w.Name, n.Trim(), StringComparison.OrdinalIgnoreCase))
                ? "Bu adda bir workspace zaten var." : null));
        if (name is null || name.Trim() == item.Name) return;
        try
        {
            await _store.RenameWorkspaceAsync(item.Id, name);
        }
        catch (InventoryConflictException ex)
        {
            ShowToast(ex.Message);
        }
    }

    // --- Groups ---------------------------------------------------------------------------------

    [RelayCommand]
    private Task NewGroupAsync() => CreateGroupAsync(null);

    [RelayCommand]
    private Task NewSubgroupAsync(GroupItem? parent) => parent is null ? Task.CompletedTask : CreateGroupAsync(parent.Id);

    private async Task CreateGroupAsync(Guid? parentId)
    {
        var title = parentId is null ? "Yeni grup" : $"“{_store.Search.GroupPath(parentId)}” altında yeni grup";
        var name = await PromptAsync(new NamePromptViewModel(title, "Oluştur", "", n => _store.CheckGroupName(parentId, n)));
        if (name is null) return;
        try
        {
            await _store.CreateGroupAsync(parentId, name);
        }
        catch (InventoryConflictException ex)
        {
            ShowToast(ex.Message);
        }
    }

    [RelayCommand]
    private async Task RenameGroupAsync(GroupItem? item)
    {
        if (item is null || _store.Snapshot.Groups.FirstOrDefault(g => g.Id == item.Id) is not { } group) return;
        var name = await PromptAsync(new NamePromptViewModel($"“{group.Name}” yeniden adlandır", "Kaydet", group.Name,
            n => _store.CheckGroupName(group.ParentId, n, renaming: group.Id)));
        if (name is null || name.Trim() == group.Name) return;
        try
        {
            await _store.RenameGroupAsync(group.Id, name);
        }
        catch (InventoryConflictException ex)
        {
            ShowToast(ex.Message);
        }
    }

    [RelayCommand]
    private async Task DeleteGroupAsync(GroupItem? item)
    {
        if (item is null || _store.Snapshot.Groups.FirstOrDefault(g => g.Id == item.Id) is not { } group) return;
        var servers = _store.Snapshot.Servers.Count(s => s.GroupId == group.Id);
        var subgroups = _store.Snapshot.Groups.Count(g => g.ParentId == group.Id);
        var target = group.ParentId is null ? "Grupsuz" : _store.Search.GroupPath(group.ParentId);
        var moved = (servers, subgroups) switch
        {
            (0, 0) => "Grup boş.",
            (_, 0) => $"{servers} sunucu “{target}” altına taşınacak.",
            (0, _) => $"{subgroups} alt grup “{target}” altına taşınacak.",
            _ => $"{servers} sunucu ve {subgroups} alt grup “{target}” altına taşınacak.",
        };
        if (!await PromptAsync(new CriticalConfirmViewModel(group.Name, $"“{group.Name}” grubu silinsin mi?", _store.Search.GroupPath(group.Id), "Grubu sil",
                requireTyping: false, lead: $"{moved} Hiçbir sunucu silinmez.")))
            return;
        try
        {
            await _store.DeleteGroupAsync(group.Id);
            ShowToast($"“{group.Name}” grubu silindi");
        }
        catch (InventoryConflictException ex)
        {
            ShowToast(ex.Message);
        }
    }

    /// <summary>Moves servers into the group (null: ungrouped); the drop target of the list and the menu's "Gruba taşı".</summary>
    public async Task MoveServersAsync(IReadOnlyCollection<Guid> serverIds, Guid? groupId)
    {
        ArgumentNullException.ThrowIfNull(serverIds);
        if (serverIds.Count == 0) return;
        await _store.MoveServersAsync(serverIds, groupId);
        var target = groupId is null ? "Grupsuz" : _store.Search.GroupPath(groupId);
        ShowToast(serverIds.Count == 1 && _store.Find(serverIds.First()) is { } one
            ? $"{one.Name} → {target}"
            : $"{serverIds.Count} sunucu → {target}");
    }

    /// <summary>"Gruba taşı" choices: ungrouped, then every group by its path.</summary>
    public IReadOnlyList<(Guid? Id, string Label)> GroupChoices() =>
        [(null, "Grupsuz"), .. _store.Snapshot.Groups
            .Select(g => ((Guid?)g.Id, _store.Search.GroupPath(g.Id)))
            .OrderBy(g => g.Item2, StringComparer.CurrentCulture)];

    /// <summary>The servers a menu on <paramref name="server"/> acts on: the list selection when the server is part of it.</summary>
    public IReadOnlyList<Server> MenuTargets(Server server)
    {
        ArgumentNullException.ThrowIfNull(server);
        return Servers.SelectedRows.Count > 1 && Servers.SelectedRows.Any(r => r.Id == server.Id)
            ? Servers.SelectedRows.Select(r => r.Server).ToList()
            : [server];
    }

    public Server? FindServer(Guid id) => _store.Find(id);

    public Task ToggleFavoriteAsync(Guid serverId) => _store.ToggleFavoriteAsync(serverId);

    // --- Servers --------------------------------------------------------------------------------

    /// <summary>
    /// Deletes servers after a confirmation; with a Production server among them the name (or, for
    /// several, the count phrase) must be typed. Vault credentials stay.
    /// </summary>
    public async Task<bool> DeleteServersAsync(IReadOnlyList<Server> servers)
    {
        ArgumentNullException.ThrowIfNull(servers);
        if (servers.Count == 0) return false;
        var production = servers.Any(s => s.Environment == ServerEnvironment.Production);
        const int Listed = 8;
        var names = string.Join("\n", servers.Take(Listed).Select(s => s.Name))
            + (servers.Count > Listed ? $"\n… ve {servers.Count - Listed} sunucu daha" : "");
        const string Note = "Bağlantıları ve etiket bağları silinir; kasadaki kimlik profilleri kalır. Workspace’lerde bu sunucuların sekmeleri atlanır.";
        var confirm = servers.Count == 1
            ? new CriticalConfirmViewModel(servers[0].Name, $"“{servers[0].Name}” silinsin mi?", names, "Sunucuyu sil", production,
                production ? null : Note)
            : new CriticalConfirmViewModel($"{servers.Count} sunucuyu sil", $"{servers.Count} sunucu silinsin mi?", names, "Sunucuları sil", production,
                production ? $"Aralarında Production sunucuları var. {Note}" : Note);
        if (!await PromptAsync(confirm)) return false;

        await _store.DeleteServersAsync(servers.Select(s => s.Id).ToList());
        ShowToast(servers.Count == 1 ? $"{servers[0].Name} silindi" : $"{servers.Count} sunucu silindi");
        if (CurrentPage == Page.Detail && CurrentContent is ServerDetailViewModel { Row: { } shown } && servers.Any(s => s.Id == shown.Id)) Go(Page.Servers);
        return true;
    }

    /// <summary>Opens the editor with a copy (new ids, name "…-kopya"); nothing is saved until the user saves.</summary>
    public void DuplicateServer(Server server)
    {
        ArgumentNullException.ThrowIfNull(server);
        var name = server.Name + "-kopya";
        for (var i = 2; _store.Snapshot.Servers.Any(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)); i++)
            name = $"{server.Name}-kopya-{i}";
        var copy = server with
        {
            Id = Guid.NewGuid(),
            Name = name,
            IsFavorite = false,
            Endpoints = server.Endpoints.Select(e => e with { Id = Guid.NewGuid() }).ToList(),
        };
        OpenEditor(null, copy);
    }

    [RelayCommand]
    private async Task RestoreLastLayoutAsync()
    {
        RestoreOffer = null;
        if (_store.LastLayout is { } last) await RestoreAsync(last);
    }

    [RelayCommand]
    private void DismissRestoreOffer() => RestoreOffer = null;

    // --- Updates (Velopack) ------------------------------------------------------------------

    /// <summary>"ServerDesk 0.3.0 hazır" after unlocking, when the feed has a newer release.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdateOffer))]
    public partial string? UpdateOffer { get; private set; }

    public bool HasUpdateOffer => UpdateOffer is not null;

    private async Task CheckForUpdateAsync()
    {
        if (await _updates!.CheckAsync() is not { } update) return;
        _update = update;
        UpdateOffer = $"ServerDesk {update.TargetFullRelease.Version} hazır";
    }

    [RelayCommand]
    private void DismissUpdateOffer() => UpdateOffer = null;

    /// <summary>Downloads the update and restarts into it; open sessions are closed, so ask first if there are any.</summary>
    [RelayCommand]
    private async Task InstallUpdateAsync()
    {
        if (_updates is null || _update is not { } update) return;
        if (Terminal.Sessions.Count > 0 && !await PromptAsync(new CriticalConfirmViewModel("ServerDesk", "Güncelleme için yeniden başlatılsın mı?",
                $"{Terminal.Sessions.Count} açık oturum kapanacak.", "Güncelle ve yeniden başlat", requireTyping: false,
                lead: $"ServerDesk {update.TargetFullRelease.Version} indirilip kurulacak.")))
            return;
        UpdateOffer = "Güncelleme indiriliyor… %0";
        try
        {
            await _updates.DownloadAsync(update, percent => Dispatcher.UIThread.Post(() => UpdateOffer = $"Güncelleme indiriliyor… %{percent}"));
        }
        catch (Exception ex)
        {
            // Any failure, a checksum mismatch included: this version keeps running and the offer stays.
            UpdateOffer = $"ServerDesk {update.TargetFullRelease.Version} hazır";
            ShowToast($"Güncelleme indirilemedi: {ex.Message}");
            return;
        }
        try
        {
            _updates.ApplyAndRestart(update);
        }
        catch (Exception ex)
        {
            UpdateOffer = $"ServerDesk {update.TargetFullRelease.Version} hazır";
            ShowToast($"Güncelleme kurulamadı: {ex.Message}");
        }
    }

    /// <summary>
    /// Opens a workspace next to the current tabs (already open connections are skipped), then
    /// restores the split arrangement and the active tab.
    /// </summary>
    internal async Task RestoreAsync(Workspace workspace)
    {
        var plan = WorkspacePlanner.Plan(workspace, _store.Snapshot, Terminal.Sessions.Select(s => (s.ServerId, s.EndpointId)));
        SessionViewModel? active = null, right = null;
        var opened = 0;
        foreach (var entry in plan.Open)
        {
            if (await CreateSessionAsync(entry.Server, entry.Endpoint, null) is not { } session) continue;
            (session as RdpSessionViewModel)?.ApplyWorkspaceOptions(entry.Item.Options);
            Terminal.Open(session);
            opened++;
            if (entry.Item.Pane == 1) right ??= session;
            else if (entry.Item.IsActive || active is null) active = session;
        }

        if (opened > 0)
        {
            if (active is not null) Terminal.Active = active;
            if (plan.IsSplit && right is not null)
            {
                Terminal.IsSplit = true;
                Terminal.Secondary = right;
            }
            Go(Page.Terminal);
        }

        var skipped = plan.SkippedMissing + plan.SkippedAlreadyOpen;
        ShowToast(skipped == 0
            ? $"“{workspace.Name}”: {opened} oturum açıldı"
            : $"“{workspace.Name}”: {opened} oturum açıldı, {skipped} atlandı (açık ya da envanterde yok)");
    }

    /// <summary>Keeps the last layout current while sessions change (debounced).</summary>
    private void ScheduleLayoutSave()
    {
        _layoutSaveTimer.Stop();
        _layoutSaveTimer.Start();
    }

    private async Task SaveLastLayoutAsync()
    {
        _layoutSaveTimer.Stop();
        var layout = CaptureWorkspace(Workspace.LastLayoutId, "Son çalışma düzeni", null, WorkspaceKind.LastLayout);
        if (layout.Items.Count == 0) return; // keep the previous layout when everything is closed
        try
        {
            await _store.SaveWorkspaceAsync(layout);
        }
        catch (InventoryConflictException)
        {
            // A server was deleted between capture and save; the next change saves again.
        }
    }

    private void RefreshWorkspaces()
    {
        Workspaces.Clear();
        foreach (var w in _store.UserWorkspaces)
            Workspaces.Add(new WorkspaceListItem(w.Id, w.Name, w.Description ?? $"{w.Items.Count} oturum{(w.IsSplit ? " · bölünmüş" : "")}", w.Items.Count));
    }

    /// <summary>
    /// Called by SSH.NET on a background thread during key exchange. Known keys pass; unknown or
    /// changed keys ask the user on the UI thread, and trusted ones are written to the vault.
    /// </summary>
    private Task<bool> VerifyHostKeyAsync(Infrastructure.Ssh.SshHostKey key) =>
        VerifyTrustAsync(key.Host, key.Port, key.Algorithm, key.Fingerprint, isCertificate: false, subject: null);

    /// <summary>RDP server certificates follow the same trust-on-first-use rules, stored as "x509-sha256".</summary>
    private Task<bool> VerifyCertificateAsync(Infrastructure.Rdp.RdpCertificate certificate) =>
        VerifyTrustAsync(certificate.Host, certificate.Port, "x509-sha256", certificate.Fingerprint, isCertificate: true, certificate.Subject);

    /// <summary>Trust questions in progress; several tabs asking about the same key share one answer.</summary>
    private readonly Dictionary<(string Host, int Port, string Algorithm, string Fingerprint), Task<bool>> _trustChecks = [];

    private Task<bool> VerifyTrustAsync(string host, int port, string algorithm, string fingerprint, bool isCertificate, string? subject) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var key = (host, port, algorithm, fingerprint);
            if (_trustChecks.TryGetValue(key, out var running)) return await running;
            var check = AskTrustAsync(host, port, algorithm, fingerprint, isCertificate, subject);
            if (check.IsCompleted) return await check;
            _trustChecks[key] = check;
            try
            {
                return await check;
            }
            finally
            {
                _trustChecks.Remove(key);
            }
        });

    private async Task<bool> AskTrustAsync(string host, int port, string algorithm, string fingerprint, bool isCertificate, string? subject)
    {
        while (true)
        {
            // While locked the known hosts are not readable, so every server would look new.
            if (!_vault.IsUnlocked) return false;
            var verdict = _vault.VerifyHostKey(host, port, algorithm, fingerprint);
            if (verdict.Status == Core.Vault.HostKeyStatus.Trusted) return true;
            if (!await PromptAsync(new HostKeyPromptViewModel(host, port, algorithm, fingerprint, verdict, isCertificate, subject))) return false;

            // The question may have waited behind others: if another key of this server was accepted meanwhile,
            // the answer was given to an outdated text ("first connection"), so ask again with the warning.
            if (!_vault.IsUnlocked) return false;
            if (_vault.VerifyHostKey(host, port, algorithm, fingerprint) != verdict) continue;
            try
            {
                await _vault.TrustHostAsync(new Core.Vault.KnownHost(host, port, algorithm, fingerprint, DateTimeOffset.Now));
                return true;
            }
            catch (InvalidOperationException)
            {
                ShowToast("Kasa kilitli; host key kaydedilemedi.");
                return false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ShowToast($"Host key kasaya kaydedilemedi: {ex.Message}");
                return false;
            }
        }
    }

    private void SaveSessionToInventory(SessionViewModel session)
    {
        var now = DateTimeOffset.Now;
        var rdp = session is RdpSessionViewModel;
        var template = new Server(Guid.Empty, "", session.Host, ServerEnvironment.Unspecified, rdp ? ServerOs.Windows : ServerOs.Linux, null, false, null, [],
            [new ServerEndpoint(Guid.NewGuid(), rdp ? EndpointProtocol.Rdp : EndpointProtocol.Ssh, session.Port, null, null)], now, now);
        OpenEditor(null, template);
        session.IsSaveOffered = false;
    }

    [RelayCommand]
    private void OpenCredentials()
    {
        Editor = null;
        QuickConnectSheet = null;
        CredentialsSheet = new CredentialsViewModel(_vault, _store, _clipboard, () => KeyFilePicker(), ShowToast,
            () => CredentialsSheet = null);
    }

    /// <summary>Esc or a click on the dimmed area: closes the open sheet.</summary>
    [RelayCommand]
    private void Dismiss()
    {
        WorkspaceSheet = null;
        // Prompts must be answered (Esc rejects them) so a pending connection never hangs.
        if (Prompt is IPrompt pending)
        {
            pending.Cancel();
            ClosePrompt(pending);
            return;
        }
        CloseCommandSheet();
        Editor = null;
        QuickConnectSheet = null;
        CredentialsSheet = null;
    }
}
