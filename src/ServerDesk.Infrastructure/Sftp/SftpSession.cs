using System.Security.Cryptography;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;
using ServerDesk.Core.Commands;
using ServerDesk.Core.Files;
using ServerDesk.Infrastructure.Ssh;

namespace ServerDesk.Infrastructure.Sftp;

public sealed record RemoteEntry(string Name, string FullPath, bool IsDirectory, bool IsSymlink, long Size, DateTimeOffset Modified);

/// <summary>An SFTP operation failed; the message is shown to the user.</summary>
public sealed class SftpOperationException : Exception
{
    public SftpOperationException(string message)
        : base(message)
    {
    }

    public SftpOperationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public SftpOperationException()
    {
    }
}

/// <summary>
/// One SFTP connection to a server (design: SFTP page). Transfers write to a
/// <see cref="FileNames.PartialSuffix"/> file and rename it when complete. Verification runs
/// sha256sum over a separate exec channel, opened on first use.
/// </summary>
public sealed class SftpSession : IDisposable
{
    private readonly SshConnection _connection;
    private readonly SshTarget _target;
    private readonly SshAuth _auth;
    private readonly Func<SshHostKey, Task<bool>> _verifyHostKey;
    private readonly SemaphoreSlim _execGate = new(1, 1);
    private SshConnection? _exec;
    private bool _noRemoteHash;

    public SftpSession(SshTarget target, SshAuth auth, Func<SshHostKey, Task<bool>> verifyHostKey)
    {
        _target = target;
        _auth = auth;
        _verifyHostKey = verifyHostKey;
        _connection = SshConnection.ForSftp(target, auth, verifyHostKey);
    }

    private SftpClient Sftp => _connection.Sftp;

    /// <summary>The login's starting folder (usually the home directory).</summary>
    public string HomeDirectory { get; private set; } = RemotePath.Root;

    /// <exception cref="SshSessionException">Unreachable, host key rejected or authentication failed.</exception>
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        await _connection.ConnectAsync(cancellationToken).ConfigureAwait(false);
        HomeDirectory = Sftp.WorkingDirectory is { Length: > 0 } home ? home : RemotePath.Root;
    }

    /// <summary>Folder contents without "." and ".."; entries whose names are unsafe here are left out.</summary>
    public Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken cancellationToken) =>
        WrapAsync(async () =>
        {
            var entries = new List<RemoteEntry>();
            await foreach (var file in Sftp.ListDirectoryAsync(path, cancellationToken).ConfigureAwait(false))
            {
                if (!FileNames.IsSafe(file.Name)) continue;
                var isDirectory = file.IsDirectory;
                if (file.IsSymbolicLink)
                {
                    // Show links to folders as folders; broken links stay files.
                    try
                    {
                        isDirectory = (await Sftp.GetAsync(file.FullName, cancellationToken).ConfigureAwait(false)).IsDirectory;
                    }
                    catch (SftpPathNotFoundException)
                    {
                    }
                }
                entries.Add(new RemoteEntry(file.Name, RemotePath.Combine(path, file.Name), isDirectory, file.IsSymbolicLink,
                    isDirectory ? 0 : file.Length, new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero)));
            }
            return (IReadOnlyList<RemoteEntry>)entries;
        }, $"{path} listelenemedi");

    /// <summary>The entry at <paramref name="path"/>, or null when it does not exist.</summary>
    public Task<RemoteEntry?> StatAsync(string path, CancellationToken cancellationToken) =>
        WrapAsync(async () =>
        {
            try
            {
                var file = await Sftp.GetAsync(path, cancellationToken).ConfigureAwait(false);
                return (RemoteEntry?)new RemoteEntry(RemotePath.Name(path), path, file.IsDirectory, file.IsSymbolicLink,
                    file.IsDirectory ? 0 : file.Length, new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero));
            }
            catch (SftpPathNotFoundException)
            {
                return null;
            }
        }, $"{path} okunamadı");

    public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken) =>
        WrapAsync(async () =>
        {
            await Sftp.CreateDirectoryAsync(path, cancellationToken).ConfigureAwait(false);
            return true;
        }, $"{RemotePath.Name(path)} klasörü oluşturulamadı");

    /// <summary>Creates the folder unless it already exists.</summary>
    public async Task EnsureDirectoryAsync(string path, CancellationToken cancellationToken)
    {
        var existing = await StatAsync(path, cancellationToken).ConfigureAwait(false);
        if (existing is { IsDirectory: true }) return;
        if (existing is not null) throw new SftpOperationException($"{path} bir dosya; aynı adla klasör oluşturulamaz.");
        await CreateDirectoryAsync(path, cancellationToken).ConfigureAwait(false);
    }

    public Task RenameAsync(string from, string to, CancellationToken cancellationToken) =>
        WrapAsync(async () =>
        {
            if (await Sftp.ExistsAsync(to, cancellationToken).ConfigureAwait(false))
                throw new SftpOperationException($"{RemotePath.Name(to)} zaten var.");
            await SftpLinkSafe.RenameAsync(Sftp, from, to, cancellationToken).ConfigureAwait(false);
            return true;
        }, $"{RemotePath.Name(from)} yeniden adlandırılamadı");

    /// <summary>Deletes a file, or a folder with everything in it. Symbolic links are removed, not followed.</summary>
    public Task DeleteAsync(RemoteEntry entry, CancellationToken cancellationToken) =>
        WrapAsync(async () =>
        {
            await DeleteRecursiveAsync(entry, cancellationToken).ConfigureAwait(false);
            return true;
        }, $"{entry.Name} silinemedi");

    private async Task DeleteRecursiveAsync(RemoteEntry entry, CancellationToken cancellationToken)
    {
        if (entry.IsDirectory && !entry.IsSymlink)
        {
            foreach (var child in await ListAsync(entry.FullPath, cancellationToken).ConfigureAwait(false))
                await DeleteRecursiveAsync(child, cancellationToken).ConfigureAwait(false);
            await Sftp.DeleteDirectoryAsync(entry.FullPath, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await SftpLinkSafe.RemoveAsync(Sftp, entry.FullPath, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Everything under a remote folder (or the file itself), folders first. Symbolic links to
    /// folders are not followed, so link loops cannot make the plan endless.
    /// </summary>
    public async Task<IReadOnlyList<TransferEntry>> PlanDownloadAsync(RemoteEntry entry, CancellationToken cancellationToken)
    {
        var plan = new List<TransferEntry>();
        async Task WalkAsync(RemoteEntry current, string relative)
        {
            if (!current.IsDirectory)
            {
                plan.Add(new TransferEntry(relative, false, current.Size));
                return;
            }
            plan.Add(new TransferEntry(relative, true, 0));
            if (current.IsSymlink) return;
            foreach (var child in await ListAsync(current.FullPath, cancellationToken).ConfigureAwait(false))
                await WalkAsync(child, relative + "/" + child.Name).ConfigureAwait(false);
        }
        await WalkAsync(entry, entry.Name).ConfigureAwait(false);
        return plan;
    }

    /// <summary>Uploads to a partial file, then replaces <paramref name="remotePath"/> with it.</summary>
    public async Task UploadAsync(string localPath, string remotePath, IProgress<long> progress, CancellationToken cancellationToken)
    {
        var partial = PartialPath(remotePath);
        try
        {
            var source = File.OpenRead(localPath);
            await using (source.ConfigureAwait(false))
            {
                await CreateNewAsync(partial, cancellationToken).ConfigureAwait(false);
                // Replacing a file keeps its permissions; until then only the owner can read the content.
                var mode = await ModeAsync(remotePath, cancellationToken).ConfigureAwait(false);
                var restoreMode = mode is { } existing && await RestrictAsync(partial, existing, cancellationToken).ConfigureAwait(false);
                await Sftp.UploadFileAsync(source, partial, true, new Forward<UploadFileProgressReport>(r => progress.Report((long)r.TotalBytesUploaded)),
                    cancellationToken).ConfigureAwait(false);
                if (restoreMode) await SetModeAsync(partial, mode!.Value, cancellationToken).ConfigureAwait(false);
            }
            await ReplaceAsync(partial, remotePath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not SftpOperationException)
        {
            await TryDeleteAsync(partial).ConfigureAwait(false);
            throw Wrap(ex, $"{Path.GetFileName(localPath)} yüklenemedi");
        }
        catch
        {
            await TryDeleteAsync(partial).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Downloads to a partial file next to <paramref name="localPath"/>, then moves it into place.</summary>
    public async Task DownloadAsync(string remotePath, string localPath, IProgress<long> progress, CancellationToken cancellationToken)
    {
        var partial = PartialPath(localPath);
        try
        {
            var target = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            await using (target.ConfigureAwait(false))
            {
                await Sftp.DownloadFileAsync(remotePath, target, new Forward<DownloadFileProgressReport>(r => progress.Report((long)r.TotalBytesDownloaded)),
                    cancellationToken).ConfigureAwait(false);
                await target.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            File.Move(partial, localPath, overwrite: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TryDeleteLocal(partial);
            throw Wrap(ex, $"{RemotePath.Name(remotePath)} indirilemedi");
        }
        catch
        {
            TryDeleteLocal(partial);
            throw;
        }
    }

    /// <summary>
    /// Compares the local file with the remote one: sizes always, SHA-256 when the server has
    /// sha256sum or shasum. Both files must be complete (after the transfer).
    /// </summary>
    public async Task<TransferVerification> VerifyAsync(string localPath, string remotePath, CancellationToken cancellationToken)
    {
        var localSize = new FileInfo(localPath).Length;
        var remote = await StatAsync(remotePath, cancellationToken).ConfigureAwait(false);
        if (remote is null || remote.Size != localSize)
            return new TransferVerification(VerificationKind.Mismatch, null,
                $"Boyut farklı: yerel {FileNames.FormatSize(localSize)}, sunucu {(remote is null ? "yok" : FileNames.FormatSize(remote.Size))}");

        string localHash;
        var stream = File.OpenRead(localPath);
        await using (stream.ConfigureAwait(false))
            localHash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));

        var remoteHash = await RemoteSha256Async(remotePath, cancellationToken).ConfigureAwait(false);
        if (remoteHash is null)
            return new TransferVerification(VerificationKind.SizeOnly, localHash, "Boyut doğrulandı (sunucuda sha256sum yok)");
        return remoteHash == localHash
            ? new TransferVerification(VerificationKind.Sha256, localHash, "SHA-256 doğrulandı")
            : new TransferVerification(VerificationKind.Mismatch, localHash, "SHA-256 farklı: dosya bozulmuş olabilir");
    }

    /// <summary>SHA-256 computed on the server; null when no hashing tool is available.</summary>
    internal async Task<string?> RemoteSha256Async(string remotePath, CancellationToken cancellationToken)
    {
        if (_noRemoteHash) return null;
        var quoted = CommandTemplate.Quote(remotePath);
        var command = $"sha256sum -- {quoted} 2>/dev/null || shasum -a 256 -- {quoted} 2>/dev/null";
        await _execGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_exec is null)
            {
                var exec = new SshConnection(_target, _auth, _verifyHostKey);
                await exec.ConnectAsync(cancellationToken).ConfigureAwait(false);
                _exec = exec;
            }
            using var ssh = _exec.Client.CreateCommand(command);
            await ssh.ExecuteAsync(cancellationToken).ConfigureAwait(false);
            var output = ssh.Result.Trim();
            if (ssh.ExitStatus == 0 && output.Length >= 64 && output[..64].All(Uri.IsHexDigit) && (output.Length == 64 || output[64] == ' '))
                return output[..64].ToLowerInvariant();
            // Not a POSIX shell or no tool: remember, so later files skip the round trip.
            _noRemoteHash = true;
            return null;
        }
        catch (Exception ex) when (ex is SshException or SshSessionException or IOException)
        {
            _noRemoteHash = true;
            return null;
        }
        finally
        {
            _execGate.Release();
        }
    }

    private const int OwnerOnly = 0b110_000_000;

    /// <summary>Permission bits of a file; null when there is no such file (or a link that leads nowhere).</summary>
    private async Task<int?> ModeAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            var a = await Sftp.GetAttributesAsync(path, cancellationToken).ConfigureAwait(false);
            if (a.IsSymbolicLink) return null;
            ReadOnlySpan<bool> bits =
            [
                a.OwnerCanRead, a.OwnerCanWrite, a.OwnerCanExecute,
                a.GroupCanRead, a.GroupCanWrite, a.GroupCanExecute,
                a.OthersCanRead, a.OthersCanWrite, a.OthersCanExecute,
            ];
            var mode = 0;
            foreach (var bit in bits) mode = (mode << 1) | (bit ? 1 : 0);
            return mode;
        }
        catch (SftpPathNotFoundException)
        {
            return null;
        }
    }

    /// <summary>SSH.NET takes the mode as octal digits written in decimal (600, 755).</summary>
    private Task SetModeAsync(string path, int mode, CancellationToken cancellationToken) =>
        Task.Run(() => Sftp.ChangePermissions(path, (short)(((mode >> 6) & 7) * 100 + ((mode >> 3) & 7) * 10 + (mode & 7))), cancellationToken);

    /// <summary>A name next to <paramref name="path"/> that others cannot guess, so they cannot put a file or link there first.</summary>
    private static string PartialPath(string path) => $"{path}.{Guid.NewGuid():N}{FileNames.PartialSuffix}";

    /// <summary>Creates an empty file; fails if anything, a link included, already has that name.</summary>
    private Task CreateNewAsync(string path, CancellationToken cancellationToken) =>
        Task.Run(() => Sftp.Open(path, FileMode.CreateNew, FileAccess.Write).Dispose(), cancellationToken);

    /// <summary>
    /// Makes the still empty partial file for replacing a file with <paramref name="mode"/> readable by
    /// the owner only: a new file gets the server's default, often world-readable,
    /// which would expose a key file. Returns whether the server lets us set permissions.
    /// </summary>
    /// <exception cref="SftpOperationException">The new file would be open to more users than the old one.</exception>
    private async Task<bool> RestrictAsync(string partial, int mode, CancellationToken cancellationToken)
    {
        try
        {
            await SetModeAsync(partial, OwnerOnly, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (SshException ex) when (ex is not SshConnectionException)
        {
            // Servers without chmod (Windows, object-storage gateways) refuse it. Fine unless it widens access.
            var actual = await ModeAsync(partial, cancellationToken).ConfigureAwait(false) ?? 0;
            if ((actual & ~mode & 0b111_111) != 0)
                throw new SftpOperationException("Var olan dosyanın izinleri korunamadı; dosyanın üzerine yazılmadı.", ex);
            return false;
        }
    }

    /// <summary>
    /// Atomic replace where the server supports posix-rename; otherwise the old file steps aside until
    /// the new one is in place, so a failure never loses both.
    /// </summary>
    private async Task ReplaceAsync(string partial, string target, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Run(() => Sftp.RenameFile(partial, target, isPosix: true), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is NotSupportedException || (ex is SshException and not SshConnectionException))
        {
            if (!await Sftp.ExistsAsync(target, cancellationToken).ConfigureAwait(false))
            {
                await Sftp.RenameFileAsync(partial, target, cancellationToken).ConfigureAwait(false);
                return;
            }
            // From here on a cancel must not stop half way.
            var aside = PartialPath(target);
            await Sftp.RenameFileAsync(target, aside, CancellationToken.None).ConfigureAwait(false);
            try
            {
                await Sftp.RenameFileAsync(partial, target, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                await Sftp.RenameFileAsync(aside, target, CancellationToken.None).ConfigureAwait(false);
                throw;
            }
            await TryDeleteAsync(aside).ConfigureAwait(false);
        }
    }

    private async Task TryDeleteAsync(string remotePath)
    {
        try
        {
            if (Sftp.IsConnected) await SftpLinkSafe.RemoveAsync(Sftp, remotePath, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SshException or IOException or ObjectDisposedException)
        {
            // Best effort: a leftover .serverdesk-part file is harmless.
        }
    }

    private static void TryDeleteLocal(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static async Task<T> WrapAsync<T>(Func<Task<T>> work, string what)
    {
        try
        {
            return await work().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not SftpOperationException)
        {
            throw Wrap(ex, what);
        }
    }

    private static Exception Wrap(Exception ex, string what) => ex switch
    {
        SftpOperationException => ex,
        SftpPermissionDeniedException => new SftpOperationException($"{what}: izin yok.", ex),
        SftpPathNotFoundException => new SftpOperationException($"{what}: bulunamadı.", ex),
        SshConnectionException or ObjectDisposedException => new SftpOperationException($"{what}: bağlantı koptu.", ex),
        UnauthorizedAccessException => new SftpOperationException($"{what}: bu bilgisayarda yazma izni yok.", ex),
        SshException or IOException => new SftpOperationException($"{what}: {ex.Message}", ex),
        _ => new SftpOperationException($"{what}: {ex.Message}", ex),
    };

    /// <summary>
    /// Passes reports on synchronously; <see cref="Progress{T}"/> would post them to the thread pool,
    /// so the last one could arrive after the transfer has finished.
    /// </summary>
    private sealed class Forward<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    public void Dispose()
    {
        _exec?.Dispose();
        _connection.Dispose();
        _execGate.Dispose();
    }
}

/// <summary>Plans uploads from this machine.</summary>
public static class LocalFiles
{
    /// <summary>
    /// Everything under a local folder (or the file itself), folders first. Symbolic links and
    /// junctions to folders are not followed.
    /// </summary>
    public static IReadOnlyList<TransferEntry> PlanUpload(string path)
    {
        var plan = new List<TransferEntry>();
        void Walk(FileSystemInfo item, string relative)
        {
            if (item is FileInfo file)
            {
                plan.Add(new TransferEntry(relative, false, file.Length));
                return;
            }
            plan.Add(new TransferEntry(relative, true, 0));
            if (item.LinkTarget is not null) return;
            foreach (var child in ((DirectoryInfo)item).EnumerateFileSystemInfos().OrderBy(c => c.Name, StringComparer.Ordinal))
                Walk(child, relative + "/" + child.Name);
        }
        FileSystemInfo root = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
        Walk(root, root.Name);
        return plan;
    }
}
