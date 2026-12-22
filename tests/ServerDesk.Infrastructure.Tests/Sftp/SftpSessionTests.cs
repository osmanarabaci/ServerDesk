using System.Security.Cryptography;
using ServerDesk.Core.Files;
using ServerDesk.Infrastructure.Sftp;
using ServerDesk.Infrastructure.Ssh;
using ServerDesk.Infrastructure.Tests.Ssh;
using ServerDesk.Infrastructure.Tests.Vault;

namespace ServerDesk.Infrastructure.Tests.Sftp;

/// <summary>SFTP against the spike's OpenSSH container (skipped when it is not running).</summary>
public sealed class SftpSessionTests : IAsyncLifetime
{
    private readonly TempDirectory _local = new();
    private SftpSession? _session;
    private string _remote = "";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private SftpSession Session => _session!;

    public async ValueTask InitializeAsync()
    {
        var key = SshTerminalSessionTests.RequireServer();
        _session = new SftpSession(new SshTarget(SshTerminalSessionTests.Host, SshTerminalSessionTests.Port, "dev"),
            new SshAuth(null, File.ReadAllText(key), null), _ => Task.FromResult(true));
        await _session.ConnectAsync(Token);
        _remote = RemotePath.Combine(Session.HomeDirectory, "sd-test-" + Guid.NewGuid().ToString("N")[..8]);
        await Session.CreateDirectoryAsync(_remote, Token);
    }

    public async ValueTask DisposeAsync()
    {
        if (_session is not null)
        {
            if (await _session.StatAsync(_remote, CancellationToken.None) is { } dir) await _session.DeleteAsync(dir, CancellationToken.None);
            _session.Dispose();
        }
        _local.Dispose();
    }

    private string LocalFile(string name, int size)
    {
        var path = _local.File(name);
        var data = new byte[size];
        new Random(size).NextBytes(data);
        File.WriteAllBytes(path, data);
        return path;
    }

    private static IProgress<long> Ignore => new Progress<long>(_ => { });

    [Fact]
    public async Task Upload_ThenDownload_VerifiesSha256()
    {
        var source = LocalFile("veri ğüş.bin", 3 * 1024 * 1024 + 17);
        var remote = RemotePath.Combine(_remote, "veri ğüş.bin");
        long reported = 0;

        await Session.UploadAsync(source, remote, new SyncProgress(b => reported = b), Token);
        var upload = await Session.VerifyAsync(source, remote, Token);

        Assert.Equal(VerificationKind.Sha256, upload.Kind);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(source))), upload.Sha256);
        Assert.Equal(new FileInfo(source).Length, reported);
        Assert.DoesNotContain(await Session.ListAsync(_remote, Token), e => e.Name.EndsWith(FileNames.PartialSuffix, StringComparison.Ordinal));

        var target = _local.File("indirilen.bin");
        await Session.DownloadAsync(remote, target, Ignore, Token);
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(target));
        Assert.Equal(VerificationKind.Sha256, (await Session.VerifyAsync(target, remote, Token)).Kind);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(target)!, "*" + FileNames.PartialSuffix));
    }

    [Fact]
    public async Task Verify_DifferentContent_IsMismatch()
    {
        var a = LocalFile("a.bin", 4096);
        var remote = RemotePath.Combine(_remote, "a.bin");
        await Session.UploadAsync(a, remote, Ignore, Token);
        var b = _local.File("b.bin");
        var bytes = File.ReadAllBytes(a);
        bytes[100] ^= 0xFF; // same size, different content
        File.WriteAllBytes(b, bytes);

        var result = await Session.VerifyAsync(b, remote, Token);

        Assert.Equal(VerificationKind.Mismatch, result.Kind);
        Assert.Contains("SHA-256", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Upload_Cancelled_LeavesExistingFileIntact()
    {
        var original = LocalFile("orijinal.bin", 2048);
        var remote = RemotePath.Combine(_remote, "hedef.bin");
        await Session.UploadAsync(original, remote, Ignore, Token);

        var big = LocalFile("buyuk.bin", 64 * 1024 * 1024);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var progress = new SyncProgress(b => { if (b > 0) cancel.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Session.UploadAsync(big, remote, progress, cancel.Token));

        Assert.Equal(VerificationKind.Sha256, (await Session.VerifyAsync(original, remote, Token)).Kind);
        Assert.DoesNotContain(await Session.ListAsync(_remote, Token), e => e.Name.EndsWith(FileNames.PartialSuffix, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Upload_OverExistingFile_Replaces()
    {
        var remote = RemotePath.Combine(_remote, "x.txt");
        await Session.UploadAsync(LocalFile("x1.txt", 100), remote, Ignore, Token);
        var second = LocalFile("x2.txt", 50);

        await Session.UploadAsync(second, remote, Ignore, Token);

        Assert.Equal(50, (await Session.StatAsync(remote, Token))!.Size);
    }

    [Fact]
    public async Task Folders_PlanCreateListRenameDelete()
    {
        var root = Path.Combine(_local.Path, "proje");
        Directory.CreateDirectory(Path.Combine(root, "alt", "derin"));
        File.WriteAllText(Path.Combine(root, "a.txt"), "a");
        File.WriteAllText(Path.Combine(root, "alt", "derin", "b.txt"), "bb");

        var plan = LocalFiles.PlanUpload(root);
        Assert.Equal(["proje", "proje/a.txt", "proje/alt", "proje/alt/derin", "proje/alt/derin/b.txt"], plan.Select(p => p.RelativePath));
        foreach (var entry in plan)
        {
            var remote = RemotePath.CombineRelative(_remote, entry.RelativePath);
            if (entry.IsDirectory) await Session.EnsureDirectoryAsync(remote, Token);
            else await Session.UploadAsync(FileNames.LocalPathInside(_local.Path, entry.RelativePath), remote, Ignore, Token);
        }

        var folder = Assert.Single(await Session.ListAsync(_remote, Token));
        Assert.True(folder.IsDirectory);
        var download = await Session.PlanDownloadAsync(folder, Token);
        Assert.Equal(plan.Select(p => (p.RelativePath, p.IsDirectory, p.Size)), download.Select(p => (p.RelativePath, p.IsDirectory, p.Size)));

        var renamed = RemotePath.Combine(_remote, "proje-2");
        await Session.RenameAsync(folder.FullPath, renamed, Token);
        await Session.CreateDirectoryAsync(folder.FullPath, Token);
        await Assert.ThrowsAsync<SftpOperationException>(() => Session.RenameAsync(renamed, folder.FullPath, Token));

        await Session.DeleteAsync((await Session.StatAsync(renamed, Token))!, Token);
        Assert.Equal(["proje"], (await Session.ListAsync(_remote, Token)).Select(e => e.Name));
    }

    [Fact]
    public async Task List_MissingFolder_ThrowsFriendlyError()
    {
        var ex = await Assert.ThrowsAsync<SftpOperationException>(() => Session.ListAsync(RemotePath.Combine(_remote, "yok"), Token));
        Assert.Contains("bulunamadı", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>Reports on the calling thread (Progress&lt;T&gt; would post to the thread pool).</summary>
    private sealed class SyncProgress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }

    private static async Task<string> RunAsync(string command)
    {
        var key = SshTerminalSessionTests.RequireServer();
        var output = new System.Text.StringBuilder();
        await SshCommandRunner.RunAsync(new SshTarget(SshTerminalSessionTests.Host, SshTerminalSessionTests.Port, "dev"),
            new SshAuth(null, await File.ReadAllTextAsync(key, Token), null), _ => Task.FromResult(true), command,
            (text, _) => output.Append(text), Token);
        return output.ToString().Trim();
    }

    [Fact]
    public async Task DeleteAndRename_ActOnTheLink_NotOnWhatItPointsTo()
    {
        await RunAsync($"cd '{_remote}' && mkdir hedef baglar && echo a > hedef/a.txt && echo b > hedef/b.txt && ln -s ../hedef/a.txt baglar/dosya"
                       + " && ln -s ../hedef baglar/klasor && ln -s ../hedef/b.txt tek && ln -s hedef/b.txt eski && ln -s yok kopuk");

        async Task<RemoteEntry> EntryAsync(string name) => Assert.Single(await Session.ListAsync(_remote, Token), e => e.Name == name);
        await Session.RenameAsync(RemotePath.Combine(_remote, "eski"), RemotePath.Combine(_remote, "yeni"), Token);
        Assert.Equal("symbolic link", await RunAsync($"stat -c %F '{_remote}/yeni'"));
        foreach (var name in new[] { "yeni", "tek", "kopuk", "baglar" }) await Session.DeleteAsync(await EntryAsync(name), Token);

        Assert.Equal("a.txt b.txt", await RunAsync($"cd '{_remote}/hedef' && echo *"));
        Assert.Equal("hedef", await RunAsync($"cd '{_remote}' && echo *"));
    }

    [Fact]
    public async Task Upload_LinkPlantedAtAGuessableName_IsNotFollowed()
    {
        var remote = RemotePath.Combine(_remote, "rapor.txt");
        var victim = RemotePath.Combine(_remote, "baskasinin.txt");
        await RunAsync($"printf dokunma > '{victim}'; ln -s '{victim}' '{remote}{FileNames.PartialSuffix}'");

        await Session.UploadAsync(LocalFile("rapor.txt", 100), remote, Ignore, Token);

        Assert.Equal("dokunma", await RunAsync($"cat '{victim}'"));
        Assert.Equal("regular file", await RunAsync($"stat -c %F '{remote}'"));
        Assert.Equal(100, (await Session.StatAsync(remote, Token))!.Size);
    }

    [Fact]
    public async Task Upload_OverExistingFile_KeepsItsPermissions()
    {
        var remote = RemotePath.Combine(_remote, "gizli.conf");
        await Session.UploadAsync(LocalFile("ilk.bin", 100), remote, Ignore, Token);

        foreach (var mode in new[] { "600", "750" })
        {
            await RunAsync($"chmod {mode} '{remote}'");
            var source = LocalFile($"yeni-{mode}.bin", 200 + mode[0]);
            // While the content arrives the partial file is already closed to others.
            var during = "";
            await Session.UploadAsync(source, remote, new SyncProgress(_ =>
            {
                if (during.Length == 0) during = RunAsync($"stat -c %a '{remote}'.*{FileNames.PartialSuffix}").GetAwaiter().GetResult();
            }), Token);

            Assert.Equal("600", during);
            Assert.Equal(mode, await RunAsync($"stat -c %a '{remote}'"));
            Assert.Equal(VerificationKind.Sha256, (await Session.VerifyAsync(source, remote, Token)).Kind);
        }
    }
}
