using ServerDesk.Core.Inventory;

namespace ServerDesk.App.ViewModels;

/// <summary>What pages ask of the shell: navigation, sheets and toasts.</summary>
public interface IShellNavigator
{
    void OpenDetail(Guid serverId);

    /// <summary>Opens the server sheet; <paramref name="server"/> null adds a new one.</summary>
    void OpenEditor(Server? server);

    void ShowToast(string message);
}
