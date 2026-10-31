using ServerDesk.Core.Settings;

namespace ServerDesk.App.Services;

/// <summary>The current settings; every change is stored and announced.</summary>
public sealed class SettingsService
{
    private readonly ISettingsRepository _repository;

    public SettingsService(ISettingsRepository repository)
    {
        ArgumentNullException.ThrowIfNull(repository);
        _repository = repository;
    }

    public AppSettings Current { get; private set; } = new();

    /// <summary>Raised on the UI thread after a load or a change.</summary>
    public event EventHandler? Changed;

    public async Task LoadAsync()
    {
        try
        {
            Current = await _repository.LoadAsync().ConfigureAwait(true);
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            Current = new AppSettings();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Applies the change at once; a storage error keeps it for this run only.</summary>
    public async Task UpdateAsync(Func<AppSettings, AppSettings> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var next = change(Current).Normalized();
        if (next == Current) return;
        Current = next;
        Changed?.Invoke(this, EventArgs.Empty);
        try
        {
            await _repository.SaveAsync(next).ConfigureAwait(true);
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
        }
    }
}

/// <summary>Settings kept in memory only (tests, or a shell built without storage).</summary>
public sealed class MemorySettingsRepository : ISettingsRepository
{
    private AppSettings _settings = new();

    public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(_settings);

    public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        _settings = settings;
        return Task.CompletedTask;
    }
}
