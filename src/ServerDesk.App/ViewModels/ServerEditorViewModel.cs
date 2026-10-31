using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerDesk.App.Presentation;
using ServerDesk.App.Services;
using ServerDesk.Core.Inventory;

namespace ServerDesk.App.ViewModels;

public sealed record GroupOption(Guid? Id, string Label);

public sealed record EnvironmentOption(ServerEnvironment Value, string Label);

public sealed record OsOption(ServerOs Value, string Label);

public sealed record ProtocolOption(EndpointProtocol Value, string Label);

public sealed partial class EndpointEditorViewModel : ObservableObject
{
    public EndpointEditorViewModel(ServerEndpoint? endpoint, IReadOnlyList<ProtocolOption> protocols, IReadOnlyList<CredentialOption> credentials)
    {
        Id = endpoint?.Id ?? Guid.NewGuid();
        _options = endpoint?.Options;
        Database = endpoint is null ? "" : Core.Databases.DbSql.DatabaseName(endpoint) ?? "";
        // Keep an assignment whose credential is not in this vault visible instead of dropping it silently.
        Credentials = endpoint?.CredentialId is { } id && credentials.All(c => c.Id != id)
            ? [.. credentials, new CredentialOption(id, "Kasada bulunamadı")]
            : credentials;
        Credential = Credentials.First(c => c.Id == endpoint?.CredentialId);
        Protocols = protocols;
        Protocol = protocols.First(p => p.Value == (endpoint?.Protocol ?? EndpointProtocol.Ssh));
        Port = (endpoint?.Port ?? EndpointDefaults.Port(Protocol.Value)).ToString(CultureInfo.InvariantCulture);
    }

    public Guid Id { get; }

    private readonly string? _options;

    /// <summary>Endpoint options as stored: the database name for database protocols, otherwise kept as loaded.</summary>
    public string? Options => IsDatabase
        ? Database.Trim().Length > 0 ? System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { ["database"] = Database.Trim() }) : null
        : _options;

    /// <summary>Database name for MSSQL / PostgreSQL / MySQL endpoints (empty: the server's default).</summary>
    [ObservableProperty]
    public partial string Database { get; set; }

    public bool IsDatabase => Core.Databases.DbSql.EngineOf(Protocol.Value) is not null;

    public IReadOnlyList<CredentialOption> Credentials { get; }

    [ObservableProperty]
    public partial CredentialOption Credential { get; set; }

    public IReadOnlyList<ProtocolOption> Protocols { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDatabase))]
    public partial ProtocolOption Protocol { get; set; }

    [ObservableProperty]
    public partial string Port { get; set; }

    /// <summary>Switching protocol moves the port along while it still holds the old default.</summary>
    partial void OnProtocolChanged(ProtocolOption oldValue, ProtocolOption newValue)
    {
        if (oldValue is not null && Port == EndpointDefaults.Port(oldValue.Value).ToString(CultureInfo.InvariantCulture))
            Port = EndpointDefaults.Port(newValue.Value).ToString(CultureInfo.InvariantCulture);
    }
}

/// <summary>Add / edit server sheet (not in the design; built in the Quick Connect sheet's style).</summary>
public sealed partial class ServerEditorViewModel : ObservableObject
{
    private readonly InventoryStore _store;
    private readonly Server? _original;
    private readonly Action<Server?> _close;
    private readonly Func<Server, Task<bool>>? _deleteServer;

    /// <param name="server">Server to edit, or null to add one.</param>
    /// <param name="template">Prefill for a new server (Quick Connect save flow); ignored when editing.</param>
    /// <param name="deleteServer">
    /// Confirms and deletes the server (the shell's rule: the name on Production); returns whether it
    /// did. Without it, Delete asks once more in the sheet.
    /// </param>
    public ServerEditorViewModel(InventoryStore store, Server? server, Action<Server?> close, Server? template = null,
        IReadOnlyList<CredentialOption>? credentials = null, Func<Server, Task<bool>>? deleteServer = null)
    {
        _deleteServer = deleteServer;
        CredentialOptions = [new CredentialOption(null, "Kimlik yok"), .. credentials ?? []];
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(close);
        _store = store;
        _original = server;
        _close = close;

        GroupOptions = [new GroupOption(null, "Grupsuz"), .. store.Snapshot.Groups
            .Select(g => new GroupOption(g.Id, store.Search.GroupPath(g.Id)))
            .OrderBy(g => g.Label, StringComparer.CurrentCulture)];

        var tagNames = store.Snapshot.Tags.ToDictionary(t => t.Id, t => t.Name);
        var source = server ?? template;
        Name = source?.Name ?? "";
        Host = source?.Host ?? "";
        Environment = EnvironmentOptions.First(o => o.Value == (source?.Environment ?? ServerEnvironment.Unspecified));
        Os = OsOptions.First(o => o.Value == (source?.Os ?? ServerOs.Linux));
        Group = GroupOptions.FirstOrDefault(g => g.Id == source?.GroupId) ?? GroupOptions[0];
        Tags = source is null ? "" : string.Join(", ", source.TagIds.Select(id => tagNames.GetValueOrDefault(id)).OfType<string>());
        IsFavorite = server?.IsFavorite ?? false;
        Notes = source?.Notes ?? "";
        foreach (var endpoint in source?.Endpoints ?? [new ServerEndpoint(Guid.NewGuid(), EndpointProtocol.Ssh, 22, null, null)])
            Endpoints.Add(new EndpointEditorViewModel(endpoint, ProtocolOptions, CredentialOptions));
    }

    public IReadOnlyList<CredentialOption> CredentialOptions { get; }

    public bool IsNew => _original is null;

    public string Title => IsNew ? "Sunucu ekle" : "Sunucuyu düzenle";

    public string Subtitle => IsNew
        ? "Sunucu bir kez kaydedilir; SSH, RDP ve veritabanı bağlantıları aynı kayıttan açılır."
        : _original!.Name;

    public IReadOnlyList<EnvironmentOption> EnvironmentOptions { get; } =
        EnvironmentStyle.Ordered.Select(e => new EnvironmentOption(e, EnvironmentStyle.For(e).Name)).ToList();

    public IReadOnlyList<OsOption> OsOptions { get; } =
        [new(ServerOs.Linux, "Linux"), new(ServerOs.Windows, "Windows"), new(ServerOs.Unknown, "Bilinmiyor")];

    public IReadOnlyList<ProtocolOption> ProtocolOptions { get; } =
        Enum.GetValues<EndpointProtocol>().Select(p => new ProtocolOption(p, OsText.ProtocolName(p))).ToList();

    public IReadOnlyList<GroupOption> GroupOptions { get; }

    public ObservableCollection<EndpointEditorViewModel> Endpoints { get; } = [];

    [ObservableProperty]
    public partial string Name { get; set; }

    [ObservableProperty]
    public partial string Host { get; set; }

    [ObservableProperty]
    public partial EnvironmentOption Environment { get; set; }

    [ObservableProperty]
    public partial OsOption Os { get; set; }

    [ObservableProperty]
    public partial GroupOption Group { get; set; }

    [ObservableProperty]
    public partial string Tags { get; set; }

    [ObservableProperty]
    public partial bool IsFavorite { get; set; }

    [ObservableProperty]
    public partial string Notes { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string Error { get; set; } = "";

    [ObservableProperty]
    public partial bool IsConfirmingDelete { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial bool IsBusy { get; set; }

    public bool HasError => Error.Length > 0;

    /// <summary>Production saves are emphasized in the sheet.</summary>
    public bool IsProduction => Environment.Value == ServerEnvironment.Production;

    partial void OnEnvironmentChanged(EnvironmentOption value) => OnPropertyChanged(nameof(IsProduction));

    [RelayCommand]
    private void AddEndpoint()
    {
        var used = Endpoints.Select(e => e.Protocol.Value).ToHashSet();
        var next = ProtocolOptions.FirstOrDefault(p => !used.Contains(p.Value)) ?? ProtocolOptions[0];
        Endpoints.Add(new EndpointEditorViewModel(new ServerEndpoint(Guid.NewGuid(), next.Value, EndpointDefaults.Port(next.Value), null, null), ProtocolOptions, CredentialOptions));
    }

    [RelayCommand]
    private void RemoveEndpoint(EndpointEditorViewModel? endpoint)
    {
        if (endpoint is not null) Endpoints.Remove(endpoint);
    }

    [RelayCommand]
    private void Cancel() => _close(null);

    /// <summary>Returns the error to show, or null when the form is valid.</summary>
    internal string? Validate(out List<ServerEndpoint> endpoints)
    {
        endpoints = [];
        if (string.IsNullOrWhiteSpace(Name)) return "Sunucu adı gerekli.";
        if (string.IsNullOrWhiteSpace(Host)) return "Host veya IP gerekli.";
        if (Host.Trim().Contains(' ', StringComparison.Ordinal)) return "Host boşluk içeremez.";

        foreach (var row in Endpoints)
        {
            if (!int.TryParse(row.Port, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
                return $"{row.Protocol.Label} için port 1–65535 arasında olmalı.";
            if (endpoints.Any(e => e.Protocol == row.Protocol.Value && e.Port == port))
                return $"{row.Protocol.Label} :{port} iki kez tanımlı.";
            endpoints.Add(new ServerEndpoint(row.Id, row.Protocol.Value, port, row.Credential.Id, row.Options));
        }
        return null;
    }

    private bool CanSave() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        if (Validate(out var endpoints) is { } error)
        {
            Error = error;
            return;
        }

        IsBusy = true;
        Error = "";
        try
        {
            var tagIds = await _store.EnsureTagsAsync(Tags.Split(',', ';'));
            var now = DateTimeOffset.Now;
            var server = new Server(
                _original?.Id ?? Guid.NewGuid(), Name.Trim(), Host.Trim(), Environment.Value, Os.Value, Group.Id,
                IsFavorite, string.IsNullOrWhiteSpace(Notes) ? null : Notes.Trim(), tagIds, endpoints,
                _original?.CreatedAt ?? now, now);
            await _store.SaveServerAsync(server);
            _close(server);
        }
        catch (InventoryConflictException ex)
        {
            Error = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (_original is null) return;
        if (_deleteServer is not null)
        {
            if (await _deleteServer(_original)) _close(null);
            return;
        }
        if (!IsConfirmingDelete)
        {
            IsConfirmingDelete = true;
            return;
        }
        await _store.DeleteServerAsync(_original.Id);
        _close(null);
    }
}
