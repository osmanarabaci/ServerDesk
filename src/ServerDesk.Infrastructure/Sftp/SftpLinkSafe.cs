using System.Reflection;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace ServerDesk.Infrastructure.Sftp;

/// <summary>
/// Remove and rename that act on the given path itself. The public SSH.NET methods first resolve the
/// path on the server, so for a symbolic link they delete or move the file it points to. The requests
/// below them do not resolve anything, but are internal; without them the action is refused.
/// </summary>
internal static class SftpLinkSafe
{
    private static readonly PropertyInfo? Session = typeof(SftpClient).GetProperty("SftpSession", BindingFlags.Instance | BindingFlags.NonPublic);

    private static readonly MethodInfo? RemoveRequest =
        Session?.PropertyType.GetMethod("RequestRemoveAsync", [typeof(string), typeof(CancellationToken)]);

    private static readonly MethodInfo? RenameRequest =
        Session?.PropertyType.GetMethod("RequestRenameAsync", [typeof(string), typeof(string), typeof(CancellationToken)]);

    /// <summary>Removes a file or a link; never what the link points to.</summary>
    public static Task RemoveAsync(SftpClient client, string path, CancellationToken cancellationToken) =>
        Bind<Func<string, CancellationToken, Task>>(client, RemoveRequest)(path, cancellationToken);

    /// <summary>Renames a file, folder or link; never what the link points to.</summary>
    public static Task RenameAsync(SftpClient client, string from, string to, CancellationToken cancellationToken) =>
        Bind<Func<string, string, CancellationToken, Task>>(client, RenameRequest)(from, to, cancellationToken);

    private static T Bind<T>(SftpClient client, MethodInfo? request) where T : Delegate
    {
        if (request is null) throw new SftpOperationException("Bu işlem kullanılan SSH.NET sürümüyle güvenle yapılamıyor.");
        var session = Session!.GetValue(client) ?? throw new SshConnectionException("Client not connected.");
        return request.CreateDelegate<T>(session);
    }
}
