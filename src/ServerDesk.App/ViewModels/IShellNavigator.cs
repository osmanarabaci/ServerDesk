using ServerDesk.Core.Inventory;

namespace ServerDesk.App.ViewModels;

/// <summary>What pages ask of the shell: navigation, sheets and toasts.</summary>
public interface IShellNavigator
{
    void OpenDetail(Guid serverId);

    /// <summary>Opens the server sheet; <paramref name="server"/> null adds a new one.</summary>
    void OpenEditor(Server? server);

    void ShowToast(string message);

    /// <summary>Asks for confirmation (the name on Production) and deletes; returns whether it did.</summary>
    Task<bool> DeleteServersAsync(IReadOnlyList<Server> servers);

    /// <summary>Opens the server sheet with an unsaved copy of the server.</summary>
    void DuplicateServer(Server server);

    /// <summary>Opens the SFTP page connected to the server.</summary>
    void OpenSftp(Guid serverId);

    /// <summary>Opens a session to the endpoint (default: the server's primary one).</summary>
    Task ConnectAsync(Server server, ServerEndpoint? endpoint = null);
}
