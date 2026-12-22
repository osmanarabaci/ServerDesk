using System.Buffers.Binary;
using ServerDesk.Core.Vault;
using ServerDesk.Infrastructure.Vault;

namespace ServerDesk.Infrastructure.Tests.Vault;

public sealed class VaultFileTests : IDisposable
{
    private const string Password = "Ana-Parola-ğüşıöç-1";
    private static readonly VaultKdfParameters FastKdf = VaultKdfParameters.Minimum;
    private static readonly DateTimeOffset At = new(2026, 10, 31, 12, 0, 0, TimeSpan.Zero);

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private string VaultPath => _temp.File("vault.sdvault");

    private static VaultContents Sample(string label = "prd-app-01") => new([
        new VaultCredential(Guid.NewGuid(), CredentialKind.Password, label, "admin", "s3cr3t-ğ", null, null, At, At),
        new VaultCredential(Guid.NewGuid(), CredentialKind.SshKey, "deploy", "deploy", null, "key-material", "pp", At, At),
    ]);

    private void CreateWithSample(VaultContents contents)
    {
        using var session = VaultFile.Create(VaultPath, Password, FastKdf);
        session.Save(contents);
    }

    [Fact]
    public void Create_ThenOpen_RoundTripsContents()
    {
        var contents = Sample();
        CreateWithSample(contents);

        using var opened = VaultFile.Open(VaultPath, Password);

        Assert.Equal(contents.Credentials, opened.Contents.Credentials);
        Assert.Equal(FastKdf, opened.Kdf);
    }

    [Fact]
    public void Create_UsesDefaultKdfParameters()
    {
        using var session = VaultFile.Create(VaultPath, Password);

        Assert.Equal(VaultKdfParameters.Default, session.Kdf);
        Assert.Equal(new VaultKdfParameters(65536, 3, 1), session.Kdf);
    }

    [Fact]
    public void Create_WhenFileExists_Throws()
    {
        CreateWithSample(Sample());

        Assert.Throws<IOException>(() => VaultFile.Create(VaultPath, Password, FastKdf));
    }

    [Fact]
    public void Create_WithWeakKdf_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            VaultFile.Create(VaultPath, Password, new VaultKdfParameters(8 * 1024, 1, 1)));
    }

    [Fact]
    public void Open_WithWrongPassword_ThrowsPasswordException()
    {
        CreateWithSample(Sample());

        Assert.Throws<VaultPasswordException>(() => VaultFile.Open(VaultPath, Password + "x"));
    }

    // Every region of the file is authenticated: changing one byte must never yield contents.
    [Theory]
    [InlineData(0, typeof(VaultFormatException))]     // magic
    [InlineData(8, typeof(VaultFormatException))]     // format_version
    [InlineData(10, typeof(VaultFormatException))]    // kdf id
    [InlineData(13, typeof(VaultPasswordException))]  // kdf memory, still allowed → other key
    [InlineData(25, typeof(VaultPasswordException))]  // salt
    [InlineData(45, typeof(VaultPasswordException))]  // vault_id (DEK AAD)
    [InlineData(60, typeof(VaultPasswordException))]  // dek_nonce
    [InlineData(80, typeof(VaultPasswordException))]  // wrapped_dek
    [InlineData(105, typeof(VaultPasswordException))] // dek_tag
    [InlineData(120, typeof(VaultCorruptedException))] // body_nonce
    [InlineData(130, typeof(VaultCorruptedException))] // body
    [InlineData(-1, typeof(VaultCorruptedException))]  // body_tag (last byte)
    public void Open_WithAnyByteChanged_Throws(int offset, Type expected)
    {
        CreateWithSample(Sample());
        var bytes = File.ReadAllBytes(VaultPath);
        var index = offset >= 0 ? offset : bytes.Length + offset;
        bytes[index] ^= 0x01;
        File.WriteAllBytes(VaultPath, bytes);

        var ex = Record.Exception(() => VaultFile.Open(VaultPath, Password).Dispose());

        Assert.IsType(expected, ex);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    [InlineData(126)]
    [InlineData(142)]
    public void Open_Truncated_ThrowsCorruptedOrFormat(int length)
    {
        CreateWithSample(Sample());
        var bytes = File.ReadAllBytes(VaultPath);
        File.WriteAllBytes(VaultPath, bytes[..length]);

        var ex = Record.Exception(() => VaultFile.Open(VaultPath, Password).Dispose());

        if (length >= 8)
            Assert.IsType<VaultCorruptedException>(ex);
        else
            Assert.IsType<VaultFormatException>(ex);
    }

    [Fact]
    public void Open_NotAVault_ThrowsFormatException()
    {
        File.WriteAllText(VaultPath, new string('x', 500));

        Assert.Throws<VaultFormatException>(() => VaultFile.Open(VaultPath, Password));
    }

    [Fact]
    public void Open_KdfBelowMinimum_ThrowsFormatException()
    {
        // A downgraded header must be refused before any key derivation.
        CreateWithSample(Sample());
        var bytes = File.ReadAllBytes(VaultPath);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(11), 1024);
        File.WriteAllBytes(VaultPath, bytes);

        Assert.Throws<VaultFormatException>(() => VaultFile.Open(VaultPath, Password));
    }

    [Fact]
    public void Save_KeepsPreviousVersionAsBackup()
    {
        using (var session = VaultFile.Create(VaultPath, Password, FastKdf))
        {
            session.Save(Sample("v1"));
            session.Save(Sample("v2"));
        }

        using var current = VaultFile.Open(VaultPath, Password);
        using var backup = VaultFile.OpenBackup(VaultPath, Password);

        Assert.Equal("v2", current.Contents.Credentials[0].Label);
        Assert.Equal("v1", backup.Contents.Credentials[0].Label);
        Assert.False(File.Exists(VaultPath + ".tmp"));
    }

    [Fact]
    public void OpenBackup_AfterBodyCorruption_RecoversAndSavesToMainPath()
    {
        using (var session = VaultFile.Create(VaultPath, Password, FastKdf))
        {
            session.Save(Sample("good"));
            session.Save(Sample("newer"));
        }
        var bytes = File.ReadAllBytes(VaultPath);
        bytes[^1] ^= 0xFF;
        File.WriteAllBytes(VaultPath, bytes);

        Assert.Throws<VaultCorruptedException>(() => VaultFile.Open(VaultPath, Password));
        using (var recovered = VaultFile.OpenBackup(VaultPath, Password))
        {
            Assert.Equal("good", recovered.Contents.Credentials[0].Label);
            recovered.Save(recovered.Contents);
        }

        using var reopened = VaultFile.Open(VaultPath, Password);
        Assert.Equal("good", reopened.Contents.Credentials[0].Label);
    }

    [Fact]
    public void Save_WithLeftoverTempFile_Succeeds()
    {
        CreateWithSample(Sample());
        File.WriteAllText(VaultPath + ".tmp", "half-written");

        using (var session = VaultFile.Open(VaultPath, Password))
            session.Save(Sample("after-crash"));

        using var reopened = VaultFile.Open(VaultPath, Password);
        Assert.Equal("after-crash", reopened.Contents.Credentials[0].Label);
    }

    [Fact]
    public void Save_UsesFreshNonceEachTime()
    {
        using var session = VaultFile.Create(VaultPath, Password, FastKdf);
        var contents = Sample();
        session.Save(contents);
        var first = File.ReadAllBytes(VaultPath);
        session.Save(contents);
        var second = File.ReadAllBytes(VaultPath);

        Assert.Equal(first[..115], second[..115]);
        Assert.NotEqual(first[115..127], second[115..127]);
        Assert.NotEqual(first[127..], second[127..]);
    }

    [Fact]
    public void ChangePassword_OldFailsNewOpensWithSameContentsAndVaultId()
    {
        var contents = Sample();
        Guid vaultId;
        using (var session = VaultFile.Create(VaultPath, Password, FastKdf))
        {
            session.Save(contents);
            vaultId = session.VaultId;
            session.ChangePassword("Yeni-Parola-2");
        }

        Assert.Throws<VaultPasswordException>(() => VaultFile.Open(VaultPath, Password));
        using var opened = VaultFile.Open(VaultPath, "Yeni-Parola-2");
        Assert.Equal(contents.Credentials, opened.Contents.Credentials);
        Assert.Equal(vaultId, opened.VaultId);
    }

    [Fact]
    public void Dispose_PreventsFurtherSaves()
    {
        var session = VaultFile.Create(VaultPath, Password, FastKdf);
        session.Dispose();

        Assert.Throws<ObjectDisposedException>(() => session.Save(Sample()));
    }

    [Fact]
    public void Save_OnUnix_CreatesOwnerOnlyFile()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix file modes only");
        }
        else
        {
            CreateWithSample(Sample());
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(VaultPath));
        }
    }

    [Fact]
    public void RestoreBackup_ReplacesDamagedVaultAndKeepsTheDamagedFile()
    {
        using (var session = VaultFile.Create(VaultPath, Password, FastKdf))
        {
            session.Save(Sample("önceki"));
            session.Save(Sample("son"));
        }
        var damaged = File.ReadAllBytes(VaultPath);
        damaged[^20] ^= 0xFF;
        File.WriteAllBytes(VaultPath, damaged);
        Assert.Throws<VaultCorruptedException>(() => VaultFile.Open(VaultPath, Password));

        // A wrong password changes nothing.
        Assert.Throws<VaultPasswordException>(() => VaultFile.RestoreBackup(VaultPath, "yanlış-parola"));
        Assert.Equal(damaged, File.ReadAllBytes(VaultPath));

        using (var restored = VaultFile.RestoreBackup(VaultPath, Password))
            Assert.Equal("önceki", restored.Contents.Credentials[0].Label);

        Assert.Equal(damaged, File.ReadAllBytes(VaultFile.DamagedPath(VaultPath)));
        using var reopened = VaultFile.Open(VaultPath, Password);
        Assert.Equal("önceki", reopened.Contents.Credentials[0].Label);
        using var backup = VaultFile.OpenBackup(VaultPath, Password);
        Assert.Equal("önceki", backup.Contents.Credentials[0].Label);
    }

    [Fact]
    public async Task Dispose_WhileSaving_NeverLeavesAnUnreadableVault()
    {
        for (var round = 0; round < 25; round++)
        {
            var path = _temp.File($"race-{round}.sdvault");
            var session = VaultFile.Create(path, Password, FastKdf);
            // Large enough that locking lands inside the encryption.
            var contents = new VaultContents(Enumerable.Range(0, 2000).Select(i =>
                new VaultCredential(Guid.NewGuid(), CredentialKind.Password, $"c{i}", "u", new string('x', 500), null, null, At, At)).ToList());
            var saving = Task.Run(() =>
            {
                try
                {
                    while (true) session.Save(contents);
                }
                catch (ObjectDisposedException)
                {
                }
            }, TestContext.Current.CancellationToken);
            await Task.Delay(5 + round % 7, TestContext.Current.CancellationToken);
            session.Dispose();
            await saving;

            using var reopened = VaultFile.Open(path, Password);
        }
    }
}
