using DeckHost.Core.Platform;
using DeckHost.Core.Plugins;
using Windows.Win32;
using Windows.Win32.UI.Input.KeyboardAndMouse;

namespace DeckHost.Core.Input;

public interface IKeyboard
{
    /// <summary>True if the user is physically holding Ctrl, Alt, Shift or Win right now.</summary>
    bool AnyModifierHeld();
    void Send(IReadOnlyList<KeyStroke> strokes);
}

/// <summary>SendInput with KEYEVENTF_SCANCODE (+ EXTENDEDKEY where the scan code needs it).</summary>
public sealed unsafe class WindowsKeyboard : IKeyboard
{
    private static readonly int[] ModifierVks = [0x10, 0x11, 0x12, 0x5B, 0x5C];

    public bool AnyModifierHeld() => ModifierVks.Any(vk => (PInvoke.GetAsyncKeyState(vk) & 0x8000) != 0);

    public void Send(IReadOnlyList<KeyStroke> strokes)
    {
        var inputs = new INPUT[strokes.Count];
        for (var i = 0; i < strokes.Count; i++)
        {
            var (scan, extended) = ScanCode(strokes[i].Vk);
            var flags = KEYBD_EVENT_FLAGS.KEYEVENTF_SCANCODE;
            if (extended) flags |= KEYBD_EVENT_FLAGS.KEYEVENTF_EXTENDEDKEY;
            if (strokes[i].Up) flags |= KEYBD_EVENT_FLAGS.KEYEVENTF_KEYUP;
            inputs[i].type = INPUT_TYPE.INPUT_KEYBOARD;
            inputs[i].Anonymous.ki = new KEYBDINPUT { wScan = scan, dwFlags = flags };
        }
        fixed (INPUT* p = inputs)
            PInvoke.SendInput((uint)inputs.Length, p, sizeof(INPUT));
    }

    /// <summary>
    /// The navigation cluster shares scan codes with the numpad; MapVirtualKey reports them as non-extended,
    /// so without this flag Left arrow would arrive as Numpad 4 (typing "4" with NumLock on).
    /// </summary>
    private static readonly HashSet<ushort> NavigationVks = [0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x2D, 0x2E];

    /// <summary>MAPVK_VK_TO_VSC_EX returns 0xE0xx for some extended keys (Win, Num/); the nav cluster is added explicitly.</summary>
    internal static (ushort Scan, bool Extended) ScanCode(ushort vk)
    {
        var sc = PInvoke.MapVirtualKey(vk, MAP_VIRTUAL_KEY_TYPE.MAPVK_VK_TO_VSC_EX);
        return ((ushort)(sc & 0xFF), (sc & 0xFF00) == 0xE000 || NavigationVks.Contains(vk));
    }
}

/// <summary>
/// Captured at action arrival (SPEC §3.4): the foreground window that the tap was aimed at.
/// <see cref="Send"/> re-verifies focus and physically held modifiers immediately before SendInput.
/// </summary>
public sealed class InjectionTarget(nint hwnd, IForegroundProbe probe, IKeyboard keyboard)
{
    public nint Hwnd { get; } = hwnd;

    /// <summary>Returns null when sent, otherwise the refusal code (nothing was sent).</summary>
    public string? Send(IReadOnlyList<KeyStroke> strokes)
    {
        var now = probe.Current();
        if (now.Hwnd != Hwnd) return ResultCodes.FocusChanged;
        if (now.Elevated) return ResultCodes.Admin;
        if (keyboard.AnyModifierHeld()) return ResultCodes.ReleaseKeys;
        keyboard.Send(strokes);
        return null;
    }
}

public sealed class InjectionGuard(IForegroundProbe probe, IKeyboard keyboard) : IInjectionGuard
{
    public InjectionCapture Capture()
    {
        var fg = probe.Current();
        if (fg.Hwnd == 0) return new InjectionCapture(ResultCodes.FocusChanged, null);
        if (fg.Elevated) return new InjectionCapture(ResultCodes.Admin, null);
        return new InjectionCapture(null, new InjectionTarget(fg.Hwnd, probe, keyboard));
    }
}
