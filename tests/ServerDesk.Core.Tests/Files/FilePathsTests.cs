using ServerDesk.Core.Files;

namespace ServerDesk.Core.Tests.Files;

public sealed class FilePathsTests
{
    [Theory]
    [InlineData("/", "etc", "/etc")]
    [InlineData("/home/dev", "a.txt", "/home/dev/a.txt")]
    [InlineData("/home/dev/", "ğüş.log", "/home/dev/ğüş.log")]
    public void Combine_JoinsWithSlash(string directory, string name, string expected) =>
        Assert.Equal(expected, RemotePath.Combine(directory, name));

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("")]
    [InlineData("x\0y")]
    public void Combine_UnsafeName_Throws(string name) =>
        Assert.Throws<ArgumentException>(() => RemotePath.Combine("/tmp", name));

    [Theory]
    [InlineData("/var/www/app", "/var/www")]
    [InlineData("/var", "/")]
    [InlineData("/", "/")]
    [InlineData("/var/www/", "/var")]
    public void Parent(string path, string expected) => Assert.Equal(expected, RemotePath.Parent(path));

    [Fact]
    public void Crumbs_ListEachLevel() =>
        Assert.Equal([new("/", "/"), new("var", "/var"), new("www", "/var/www")], RemotePath.Crumbs("/var/www"));

    [Fact]
    public void LocalPathInside_StaysUnderRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "sd-root");
        Assert.Equal(Path.Combine(Path.GetFullPath(root), "a", "b.txt"), FileNames.LocalPathInside(root, "a/b.txt"));
        Assert.Throws<ArgumentException>(() => FileNames.LocalPathInside(root, "a/../../etc/passwd"));
        Assert.Throws<ArgumentException>(() => FileNames.LocalPathInside(root, "../x"));
        Assert.Throws<ArgumentException>(() => FileNames.LocalPathInside(root, "a\\..\\..\\x"));
    }

    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(1023, "1023 B")]
    [InlineData(1536, "1,5 KB")]
    [InlineData(86_400_000, "82 MB")]
    public void FormatSize(long bytes, string expected) => Assert.Equal(expected, FileNames.FormatSize(bytes));
}
