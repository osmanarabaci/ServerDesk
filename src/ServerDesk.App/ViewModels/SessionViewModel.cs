using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerDesk.App.Presentation;
using ServerDesk.Core.Inventory;

namespace ServerDesk.App.ViewModels;

public enum SessionState
{
    Waiting,
    Connecting,
    Connected,
    Closed,
}

/// <summary>A tab on the Terminal page (SSH or RDP): title, environment, state and status bar.</summary>
public abstract partial class SessionViewModel : ObservableObject, IDisposable
{
    protected static readonly IBrush Green = new SolidColorBrush(Color.Parse("#34C759"));
    protected static readonly IBrush Amber = new SolidColorBrush(Color.Parse("#FF9F0A"));
    protected static readonly IBrush Gray = new SolidColorBrush(Color.Parse("#555555"));

    private readonly Action<SessionViewModel> _saveToInventory;

    protected SessionViewModel(string title, ServerEnvironment environment, bool isSaved, string host, int port,
        Action<SessionViewModel> saveToInventory)
    {
        Title = title;
        Environment = EnvironmentStyle.For(environment);
        IsProduction = environment == ServerEnvironment.Production;
        IsSaveOffered = !isSaved;
        Host = host;
        Port = port;
        _saveToInventory = saveToInventory;
    }

    public string Title { get; }

    public abstract string Kind { get; }

    /// <summary>Inventory ids the session was opened from; <see cref="Guid.Empty"/> for Quick Connect targets.</summary>
    public Guid ServerId { get; init; }

    public Guid EndpointId { get; init; }

    /// <summary>Per-session settings kept in workspaces (RDP resolution); null when there are none.</summary>
    public virtual string? WorkspaceOptions => null;

    public EnvironmentStyle Environment { get; }

    public bool IsProduction { get; }

    public string Host { get; }

    public int Port { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(StatusDot), nameof(IsClosed), nameof(IsConnecting), nameof(IsConnected), nameof(TabColor))]
    public partial SessionState State { get; protected set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    public partial string? CloseReason { get; protected set; }

    [ObservableProperty]
    public partial string Meta { get; protected set; } = "";

    /// <summary>Design: "kayıtlı değil. Envantere ekleyin" bar for Quick Connect targets.</summary>
    [ObservableProperty]
    public partial bool IsSaveOffered { get; set; }

    [ObservableProperty]
    public partial bool IsActive { get; set; }

    public bool IsClosed => State == SessionState.Closed;

    public bool IsConnecting => State is SessionState.Waiting or SessionState.Connecting;

    public bool IsConnected => State == SessionState.Connected;

    public IBrush TabColor => IsClosed ? new SolidColorBrush(Color.Parse("#8E8E93")) : Environment.Color;

    public string StatusText => State switch
    {
        SessionState.Waiting or SessionState.Connecting => "Bağlanıyor…",
        SessionState.Connected => ConnectedText,
        _ => CloseReason ?? "Bağlantı kapalı",
    };

    protected abstract string ConnectedText { get; }

    public IBrush StatusDot => State switch
    {
        SessionState.Connected => Green,
        SessionState.Waiting or SessionState.Connecting => Amber,
        _ => Gray,
    };

    protected void MarkClosed(string reason)
    {
        if (State == SessionState.Closed) return;
        CloseReason = reason;
        State = SessionState.Closed;
    }

    [RelayCommand]
    private Task ReconnectAsync() => ReconnectCoreAsync();

    protected abstract Task ReconnectCoreAsync();

    [RelayCommand]
    private void SaveToInventory() => _saveToInventory(this);

    [RelayCommand]
    private void DismissSaveOffer() => IsSaveOffered = false;

    public abstract void Dispose();
}
