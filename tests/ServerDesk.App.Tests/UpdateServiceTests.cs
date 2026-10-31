using ServerDesk.App.Services;

namespace ServerDesk.App.Tests;

public sealed class UpdateServiceTests
{
    [Fact]
    public async Task WithoutFeed_IsOff()
    {
        var updates = new UpdateService(null);
        Assert.False(updates.IsEnabled);
        Assert.Null(await updates.CheckAsync());
    }

    /// <summary>Test and development builds are not Velopack installs, so even with a feed nothing is checked.</summary>
    [Fact]
    public async Task NotInstalled_IsOffEvenWithFeed()
    {
        var updates = new UpdateService("https://github.com/osmanarabaci/ServerDesk-releases");
        Assert.False(updates.IsEnabled);
        Assert.Null(await updates.CheckAsync());
    }
}
