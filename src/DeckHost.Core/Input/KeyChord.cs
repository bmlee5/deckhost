namespace DeckHost.Core.Input;

public readonly record struct KeyStroke(ushort Vk, bool Up);

/// <summary>
/// A Tray-defined hotkey such as "Ctrl+Shift+M" (SPEC §3.4). Parsed into virtual-key codes; the sender converts
/// them to scan codes. Ctrl+Alt+Del and Win+L are system-reserved and rejected.
/// </summary>
public sealed class KeyChord
{
    public const ushort VkShift = 0x10, VkControl = 0x11, VkAlt = 0x12, VkLWin = 0x5B;

    private static readonly (string Name, ushort Vk)[] ModifierOrder =
        [("Ctrl", VkControl), ("Alt", VkAlt), ("Shift", VkShift), ("Win", VkLWin)];

    private static readonly Dictionary<string, string> ModifierAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = "Ctrl", ["control"] = "Ctrl", ["alt"] = "Alt", ["shift"] = "Shift",
        ["win"] = "Win", ["windows"] = "Win", ["meta"] = "Win",
    };

    private static readonly Dictionary<string, ushort> Keys = BuildKeys();
    private static readonly Dictionary<ushort, string> Names = Keys
        .GroupBy(kv => kv.Value).ToDictionary(g => g.Key, g => g.First().Key);

    private KeyChord(IReadOnlyList<ushort> modifiers, ushort key)
    {
        Modifiers = modifiers;
        Key = key;
    }

    /// <summary>Modifier VKs in canonical order (Ctrl, Alt, Shift, Win).</summary>
    public IReadOnlyList<ushort> Modifiers { get; }
    public ushort Key { get; }

    public override string ToString() =>
        string.Join('+', ModifierOrder.Where(m => Modifiers.Contains(m.Vk)).Select(m => m.Name).Append(Names[Key]));

    public static KeyChord Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new FormatException("Enter a key combination such as Ctrl+Shift+M.");
        var parts = text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        var mods = new HashSet<string>();
        ushort? key = null;
        foreach (var part in parts)
        {
            if (ModifierAliases.TryGetValue(part, out var mod))
            {
                if (!mods.Add(mod)) throw new FormatException($"{mod} appears twice.");
                continue;
            }
            if (!Keys.TryGetValue(part, out var vk)) throw new FormatException($"Unknown key '{part}'.");
            if (key is not null) throw new FormatException("Use one main key plus modifiers (for example Ctrl+Shift+M).");
            key = vk;
        }
        if (key is null) throw new FormatException("A modifier alone is not a hotkey; add a main key.");

        var modifierVks = ModifierOrder.Where(m => mods.Contains(m.Name)).Select(m => m.Vk).ToArray();
        var chord = new KeyChord(modifierVks, key.Value);
        chord.Validate();
        return chord;
    }

    public static bool TryParse(string? text, out KeyChord? chord, out string? error)
    {
        try
        {
            chord = Parse(text);
            error = null;
            return true;
        }
        catch (FormatException ex)
        {
            chord = null;
            error = ex.Message;
            return false;
        }
    }

    /// <summary>For the Tray recorder: build from a pressed main key (a VK, which equals WinForms Keys) and modifiers.</summary>
    public static KeyChord FromPressed(ushort vk, bool ctrl, bool alt, bool shift, bool win)
    {
        if (!Names.ContainsKey(vk)) throw new FormatException("That key can't be used in a hotkey.");
        var mods = new List<ushort>();
        if (ctrl) mods.Add(VkControl);
        if (alt) mods.Add(VkAlt);
        if (shift) mods.Add(VkShift);
        if (win) mods.Add(VkLWin);
        var chord = new KeyChord(mods, vk);
        chord.Validate();
        return chord;
    }

    private void Validate()
    {
        var ctrl = Modifiers.Contains(VkControl);
        var alt = Modifiers.Contains(VkAlt);
        var win = Modifiers.Contains(VkLWin);
        if (ctrl && alt && Key == 0x2E) throw new FormatException("Ctrl+Alt+Del is reserved by Windows.");
        if (win && Key == 0x4C) throw new FormatException("Win+L is reserved by Windows; use the Lock PC action.");
    }

    /// <summary>Press modifiers, press and release the key, release modifiers in reverse order.</summary>
    public IReadOnlyList<KeyStroke> Strokes()
    {
        var list = new List<KeyStroke>(Modifiers.Count * 2 + 2);
        list.AddRange(Modifiers.Select(m => new KeyStroke(m, false)));
        list.Add(new KeyStroke(Key, false));
        list.Add(new KeyStroke(Key, true));
        list.AddRange(Modifiers.Reverse().Select(m => new KeyStroke(m, true)));
        return list;
    }

    public static IReadOnlyList<KeyStroke> CtrlV { get; } = Parse("Ctrl+V").Strokes();

    private static Dictionary<string, ushort> BuildKeys()
    {
        var k = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase);
        for (var c = 'A'; c <= 'Z'; c++) k[c.ToString()] = c;
        for (var d = '0'; d <= '9'; d++) k[d.ToString()] = d;
        for (var f = 1; f <= 24; f++) k["F" + f] = (ushort)(0x70 + f - 1);
        for (var n = 0; n <= 9; n++) k["Num" + n] = (ushort)(0x60 + n);
        void Add(ushort vk, params string[] names) { foreach (var n in names) k[n] = vk; }
        Add(0x08, "Backspace");
        Add(0x09, "Tab");
        Add(0x0D, "Enter", "Return");
        Add(0x13, "Pause");
        Add(0x1B, "Esc", "Escape");
        Add(0x20, "Space");
        Add(0x21, "PageUp", "PgUp");
        Add(0x22, "PageDown", "PgDn");
        Add(0x23, "End");
        Add(0x24, "Home");
        Add(0x25, "Left");
        Add(0x26, "Up");
        Add(0x27, "Right");
        Add(0x28, "Down");
        Add(0x2C, "PrintScreen", "PrtSc");
        Add(0x2D, "Insert", "Ins");
        Add(0x2E, "Delete", "Del");
        Add(0x6A, "NumMultiply");
        Add(0x6B, "NumAdd");
        Add(0x6D, "NumSubtract");
        Add(0x6E, "NumDecimal");
        Add(0x6F, "NumDivide");
        Add(0xBA, "Semicolon");
        Add(0xBB, "Equals", "Plus");
        Add(0xBC, "Comma");
        Add(0xBD, "Minus");
        Add(0xBE, "Period");
        Add(0xBF, "Slash");
        Add(0xC0, "Backquote", "Tilde");
        Add(0xDB, "BracketLeft");
        Add(0xDC, "Backslash");
        Add(0xDD, "BracketRight");
        Add(0xDE, "Quote");
        return k;
    }
}
