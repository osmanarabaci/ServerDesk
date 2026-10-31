using ServerDesk.Core.Inventory;

namespace ServerDesk.Core.Tests.Inventory;

public sealed class WorkspacePlannerTests
{
    private static readonly DateTimeOffset At = new(2026, 10, 31, 12, 0, 0, TimeSpan.Zero);

    private static Server Server(string name) => new(
        Guid.NewGuid(), name, "10.0.0.1", ServerEnvironment.Test, ServerOs.Linux, null, false, null, [],
        [new ServerEndpoint(Guid.NewGuid(), EndpointProtocol.Ssh, 22, null, null)], At, At);

    [Fact]
    public void Plan_SkipsMissingAndAlreadyOpen_KeepsOrder()
    {
        var a = Server("A");
        var b = Server("B");
        var c = Server("C");
        var inventory = new InventorySnapshot([], [], [a, b]);
        var workspace = new Workspace(Guid.NewGuid(), "W", null, WorkspaceKind.User, true,
        [
            new WorkspaceItem(a.Id, a.Endpoints[0].Id, 0, true, null),
            new WorkspaceItem(c.Id, c.Endpoints[0].Id, 0, false, null),          // server deleted
            new WorkspaceItem(b.Id, Guid.NewGuid(), 1, false, null),             // endpoint removed
            new WorkspaceItem(b.Id, b.Endpoints[0].Id, 1, false, null),
        ], At);

        var plan = WorkspacePlanner.Plan(workspace, inventory, [(a.Id, a.Endpoints[0].Id)]);

        Assert.Equal(["B"], plan.Open.Select(o => o.Server.Name));
        Assert.Equal(2, plan.SkippedMissing);
        Assert.Equal(1, plan.SkippedAlreadyOpen);
        Assert.True(plan.IsSplit);
    }

    [Fact]
    public void Plan_SplitNeedsSomethingInTheRightPane()
    {
        var a = Server("A");
        var workspace = new Workspace(Guid.NewGuid(), "W", null, WorkspaceKind.User, true,
            [new WorkspaceItem(a.Id, a.Endpoints[0].Id, 0, true, null)], At);

        Assert.False(WorkspacePlanner.Plan(workspace, new InventorySnapshot([], [], [a]), []).IsSplit);
    }
}
