using Avalonia.Input;

namespace ServerDesk.App.Rdp;

/// <summary>
/// Mac shortcuts on a Windows desktop: ⌘ held with another key is sent as Ctrl (⌘C → Ctrl+C,
/// ⌘⇧Z → Ctrl+Shift+Z), and ⌘ tapped on its own is sent as the Windows key (Start menu).
/// One instance per session; feed it every key event and send what it returns.
/// </summary>
public sealed class CommandKeys
{
    public readonly record struct Stroke(ushort Code, bool Extended, bool Down);

    private static readonly Stroke CtrlDown = new(0x1D, false, true);
    private static readonly Stroke CtrlUp = new(0x1D, false, false);
    private static readonly Stroke WinDown = new(0x5B, true, true);
    private static readonly Stroke WinUp = new(0x5B, true, false);

    private bool _commandHeld;
    private bool _sentAsCtrl;
    private bool _usedInChord;
    private readonly HashSet<PhysicalKey> _pressedWithCommand = [];

    public IReadOnlyList<Stroke> KeyDown(PhysicalKey key)
    {
        if (IsCommand(key))
        {
            _commandHeld = true;
            return [];
        }
        if (!KeyMap.TryGet(key, out var code, out var extended)) return [];
        if (!_commandHeld || IsModifier(key)) return [new(code, extended, true)];

        // macOS sends no key-up for a key pressed with ⌘, so the key goes down and up at once.
        _usedInChord = true;
        _pressedWithCommand.Add(key);
        var strokes = new List<Stroke>(3);
        if (!_sentAsCtrl)
        {
            _sentAsCtrl = true;
            strokes.Add(CtrlDown);
        }
        strokes.Add(new(code, extended, true));
        strokes.Add(new(code, extended, false));
        return strokes;
    }

    public IReadOnlyList<Stroke> KeyUp(PhysicalKey key)
    {
        if (IsCommand(key)) return Release(tapSendsWin: true);
        if (_pressedWithCommand.Remove(key)) return [];
        return KeyMap.TryGet(key, out var code, out var extended) ? [new(code, extended, false)] : [];
    }

    /// <summary>Focus left the desktop (⌘Tab, a click elsewhere): let go of a Ctrl still held down.</summary>
    public IReadOnlyList<Stroke> Reset() => Release(tapSendsWin: false);

    private List<Stroke> Release(bool tapSendsWin)
    {
        var strokes = new List<Stroke>(2);
        if (_sentAsCtrl) strokes.Add(CtrlUp);
        else if (tapSendsWin && _commandHeld && !_usedInChord)
        {
            strokes.Add(WinDown);
            strokes.Add(WinUp);
        }
        _commandHeld = _sentAsCtrl = _usedInChord = false;
        _pressedWithCommand.Clear();
        return strokes;
    }

    private static bool IsCommand(PhysicalKey key) => key is PhysicalKey.MetaLeft or PhysicalKey.MetaRight;

    private static bool IsModifier(PhysicalKey key) => key is PhysicalKey.ShiftLeft or PhysicalKey.ShiftRight
        or PhysicalKey.ControlLeft or PhysicalKey.ControlRight or PhysicalKey.AltLeft or PhysicalKey.AltRight;
}
