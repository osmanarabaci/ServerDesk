using Avalonia.Input;
using ServerDesk.App.Rdp;
using Stroke = ServerDesk.App.Rdp.CommandKeys.Stroke;

namespace ServerDesk.App.Tests;

public sealed class CommandKeysTests
{
    private static readonly Stroke CtrlDown = new(0x1D, false, true);
    private static readonly Stroke CtrlUp = new(0x1D, false, false);

    [Fact]
    public void CommandC_IsSentAsCtrlC()
    {
        var keys = new CommandKeys();
        Assert.Empty(keys.KeyDown(PhysicalKey.MetaLeft));
        Assert.Equal([CtrlDown, new(0x2E, false, true), new(0x2E, false, false)], keys.KeyDown(PhysicalKey.C));
        Assert.Empty(keys.KeyUp(PhysicalKey.C)); // already released
        Assert.Equal([CtrlUp], keys.KeyUp(PhysicalKey.MetaLeft));
    }

    [Fact]
    public void Ctrl_GoesDownOnce_ForSeveralKeys()
    {
        var keys = new CommandKeys();
        keys.KeyDown(PhysicalKey.MetaLeft);
        keys.KeyDown(PhysicalKey.A);
        Assert.DoesNotContain(CtrlDown, keys.KeyDown(PhysicalKey.C));
        Assert.Equal([CtrlUp], keys.KeyUp(PhysicalKey.MetaRight));
    }

    [Fact]
    public void ShiftWithCommand_StaysShift()
    {
        var keys = new CommandKeys();
        keys.KeyDown(PhysicalKey.MetaLeft);
        Assert.Equal([new(0x2A, false, true)], keys.KeyDown(PhysicalKey.ShiftLeft));
        Assert.Equal([CtrlDown, new(0x2C, false, true), new(0x2C, false, false)], keys.KeyDown(PhysicalKey.Z));
    }

    [Fact]
    public void CommandTappedAlone_IsTheWindowsKey()
    {
        var keys = new CommandKeys();
        keys.KeyDown(PhysicalKey.MetaLeft);
        Assert.Equal([new(0x5B, true, true), new(0x5B, true, false)], keys.KeyUp(PhysicalKey.MetaLeft));
    }

    [Fact]
    public void LosingFocus_ReleasesCtrl_AndPlainKeysPassThrough()
    {
        var keys = new CommandKeys();
        keys.KeyDown(PhysicalKey.MetaLeft);
        keys.KeyDown(PhysicalKey.V);
        Assert.Equal([CtrlUp], keys.Reset());
        Assert.Empty(keys.KeyUp(PhysicalKey.MetaLeft)); // nothing left to release, and not a tap

        Assert.Equal([new(0x2F, false, true)], keys.KeyDown(PhysicalKey.V));
        Assert.Equal([new(0x2F, false, false)], keys.KeyUp(PhysicalKey.V));
    }
}
