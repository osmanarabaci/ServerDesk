using System.Diagnostics;
using ServerDesk.Core.Inventory;

namespace ServerDesk.Core.Tests.Inventory;

public sealed class InventorySearchTests
{
    private static readonly DateTimeOffset At = new(2026, 10, 31, 12, 0, 0, TimeSpan.Zero);

    private static readonly ServerGroup Customer = new(Guid.NewGuid(), null, "Müşteri A", 0);
    private static readonly ServerGroup Prod = new(Guid.NewGuid(), Customer.Id, "Prod", 0);
    private static readonly ServerGroup Other = new(Guid.NewGuid(), null, "İç Sistemler", 1);
    private static readonly Tag Critical = new(Guid.NewGuid(), "kritik", null);

    private static Server NewServer(string name, string host = "10.0.0.1", Guid? group = null,
        ServerEnvironment environment = ServerEnvironment.Production, bool favorite = false,
        string? notes = null, params Guid[] tags) =>
        new(Guid.NewGuid(), name, host, environment, ServerOs.Linux, group, favorite, notes, tags, [], At, At);

    private static InventorySearch Search(params Server[] servers) =>
        new(new InventorySnapshot([Customer, Prod, Other], [Critical], servers));

    private static string[] Names(IEnumerable<Server> servers) => servers.Select(s => s.Name).ToArray();

    [Theory]
    [InlineData("SİSTEM-01", "sistem")]
    [InlineData("sistem-01", "SİSTEM")]
    [InlineData("DISK-01", "dısk")]
    [InlineData("GÜNEY-WEB", "guney")]
    [InlineData("şube-db", "SUBE")]
    public void Filter_IgnoresCaseDiacriticsAndTurkishI(string name, string query)
    {
        var search = Search(NewServer(name));

        Assert.Equal([name], Names(search.Filter(new InventoryFilter(query))));
    }

    [Fact]
    public void Filter_MatchesHostTagsGroupPathAndNotes()
    {
        var search = Search(
            NewServer("A", host: "db.example.local"),
            NewServer("B", tags: Critical.Id),
            NewServer("C", group: Prod.Id),
            NewServer("D", notes: "İzmir veri merkezi"),
            NewServer("E"));

        Assert.Equal(["A"], Names(search.Filter(new InventoryFilter("example"))));
        Assert.Equal(["B"], Names(search.Filter(new InventoryFilter("kritik"))));
        Assert.Equal(["C"], Names(search.Filter(new InventoryFilter("müşteri prod"))));
        Assert.Equal(["D"], Names(search.Filter(new InventoryFilter("izmir"))));
    }

    [Fact]
    public void Filter_RequiresEveryTerm()
    {
        var search = Search(NewServer("PRD-DB-01"), NewServer("PRD-APP-01"));

        Assert.Equal(["PRD-DB-01"], Names(search.Filter(new InventoryFilter("prd db"))));
    }

    [Fact]
    public void Filter_ByEnvironmentFavoritesAndGroup()
    {
        var search = Search(
            NewServer("P1", group: Prod.Id),
            NewServer("P2", group: Customer.Id, environment: ServerEnvironment.Test, favorite: true),
            NewServer("X1", group: Other.Id, favorite: true),
            NewServer("U1"));

        Assert.Equal(["X1", "P1", "U1"], Names(search.Filter(new InventoryFilter(Environment: ServerEnvironment.Production))));
        Assert.Equal(["P2", "X1"], Names(search.Filter(new InventoryFilter(FavoritesOnly: true))));
        Assert.Equal(["P2", "P1"], Names(search.Filter(new InventoryFilter(GroupId: Customer.Id))));
        Assert.Equal(["P2"], Names(search.Filter(new InventoryFilter(GroupId: Customer.Id, IncludeSubgroups: false))));
    }

    [Fact]
    public void Filter_ListsFavoritesFirstThenByName()
    {
        var search = Search(NewServer("b"), NewServer("A"), NewServer("z", favorite: true));

        Assert.Equal(["z", "A", "b"], Names(search.Filter(new InventoryFilter())));
    }

    [Fact]
    public void GroupPath_JoinsAncestors()
    {
        var search = Search();

        Assert.Equal("Müşteri A › Prod", search.GroupPath(Prod.Id));
        Assert.Equal("", search.GroupPath(null));
    }

    [Fact]
    public void Filter_250SampleServers_IsFastEnoughToRunPerKeystroke()
    {
        var search = new InventorySearch(SampleInventory.Create(250));
        search.Filter(new InventoryFilter("warmup"));

        var stopwatch = Stopwatch.StartNew();
        foreach (var query in new[] { "p", "pr", "prd", "prd d", "prd db", "kritik", "ist" })
            search.Filter(new InventoryFilter(query));

        Assert.True(stopwatch.Elapsed < TimeSpan.FromMilliseconds(100), $"{stopwatch.Elapsed.TotalMilliseconds} ms for 7 queries");
    }

    [Fact]
    public void SampleInventory_IsDeterministic()
    {
        var first = SampleInventory.Create(250, seed: 7);
        var second = SampleInventory.Create(250, seed: 7);

        Assert.Equal(first.Servers.Select(s => (s.Id, s.Name, s.Host)), second.Servers.Select(s => (s.Id, s.Name, s.Host)));
        Assert.Equal(250, first.Servers.Select(s => s.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }
}
