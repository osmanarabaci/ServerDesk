using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ServerDesk.App.ViewModels;

/// <summary>Terminal page (design: tabs, panes, Böl): open SSH and RDP sessions, the active tab and an optional second pane.</summary>
public sealed partial class TerminalViewModel : ObservableObject
{
    private readonly IShellNavigator _navigator;

    public TerminalViewModel(IShellNavigator navigator)
    {
        _navigator = navigator;
        Sessions.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasSessions));
            OnPropertyChanged(nameof(OpenCount));
        };
    }

    public ObservableCollection<SessionViewModel> Sessions { get; } = [];

    [ObservableProperty]
    public partial SessionViewModel? Active { get; set; }

    /// <summary>Right pane while split; null shows the "open a second session" hint.</summary>
    [ObservableProperty]
    public partial SessionViewModel? Secondary { get; set; }

    [ObservableProperty]
    public partial bool IsSplit { get; set; }

    /// <summary>
    /// Terminals are native webviews, drawn above every Avalonia layer (sheets, lock screen). While
    /// something must show on top, the panes are hidden; sessions and scrollback stay alive.
    /// </summary>
    [ObservableProperty]
    public partial bool IsObscured { get; set; }

    partial void OnIsObscuredChanged(bool value) => LayoutChanged?.Invoke(this, EventArgs.Empty);

    public bool HasSessions => Sessions.Count > 0;

    public int OpenCount => Sessions.Count(s => !s.IsClosed);

    /// <summary>Raised when the visible panes change, so the view can lay out the native surfaces.</summary>
    public event EventHandler? LayoutChanged;

    partial void OnActiveChanged(SessionViewModel? value)
    {
        foreach (var s in Sessions) s.IsActive = s == value;
        if (value is not null && value == Secondary) Secondary = Sessions.FirstOrDefault(s => s != value);
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    partial void OnSecondaryChanged(SessionViewModel? value) => LayoutChanged?.Invoke(this, EventArgs.Empty);

    partial void OnIsSplitChanged(bool value)
    {
        Secondary = value ? Sessions.LastOrDefault(s => s != Active) : null;
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Open(SessionViewModel session)
    {
        ArgumentNullException.ThrowIfNull(session);
        Sessions.Add(session);
        if (IsSplit && Secondary is null && Active is not null) Secondary = session;
        else Active = session;
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void Select(SessionViewModel? session)
    {
        if (session is not null) Active = session;
    }

    [RelayCommand]
    private void Close(SessionViewModel? session)
    {
        if (session is null) return;
        var index = Sessions.IndexOf(session);
        Sessions.Remove(session);
        session.Dispose();
        if (Secondary == session) Secondary = IsSplit ? Sessions.FirstOrDefault(s => s != Active) : null;
        if (Active == session) Active = Sessions.Count == 0 ? null : Sessions[Math.Clamp(index, 0, Sessions.Count - 1)];
        if (Sessions.Count < 2 && IsSplit && Secondary is null) LayoutChanged?.Invoke(this, EventArgs.Empty);
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ToggleSplit() => IsSplit = !IsSplit;

    [RelayCommand]
    private void SaveWorkspace() => (_navigator as ShellViewModel)?.SaveWorkspaceCommand.Execute(null);

    [RelayCommand]
    private void GoCommands() => (_navigator as ShellViewModel)?.Go(Page.Commands);

    [RelayCommand]
    private void NewConnection() => (_navigator as ShellViewModel)?.QuickConnectCommand.Execute(null);
}
