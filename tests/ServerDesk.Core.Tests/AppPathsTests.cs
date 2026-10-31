namespace ServerDesk.Core.Tests;

public sealed class AppPathsTests
{
    private static readonly string LocalAppData = Path.Combine(Path.GetTempPath(), "local-app-data");

    [Fact]
    public void Resolve_WithoutOverride_UsesLocalAppDataFolder()
    {
        var paths = AppPaths.Resolve(_ => null, LocalAppData);

        Assert.Equal(Path.Combine(LocalAppData, AppPaths.AppFolderName), paths.Root);
    }

    [Fact]
    public void Resolve_WithOverride_UsesOverrideAsFullPath()
    {
        var overrideRoot = Path.Combine(Path.GetTempPath(), "portable-serverdesk");

        var paths = AppPaths.Resolve(
            name => name == AppPaths.RootOverrideVariable ? overrideRoot : null,
            LocalAppData);

        Assert.Equal(Path.GetFullPath(overrideRoot), paths.Root);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Resolve_WithBlankOverride_FallsBackToLocalAppData(string blank)
    {
        var paths = AppPaths.Resolve(_ => blank, LocalAppData);

        Assert.Equal(Path.Combine(LocalAppData, AppPaths.AppFolderName), paths.Root);
    }

    [Fact]
    public void Resolve_WithoutOverrideOrLocalAppData_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => AppPaths.Resolve(_ => null, ""));
    }

    [Fact]
    public void DerivedPaths_AreUnderRoot()
    {
        var paths = new AppPaths(LocalAppData);

        Assert.Equal(Path.Combine(LocalAppData, "logs"), paths.Logs);
        Assert.Equal(Path.Combine(LocalAppData, "serverdesk.db"), paths.Database);
        Assert.Equal(Path.Combine(LocalAppData, "vault.sdvault"), paths.DefaultVault);
    }
}
