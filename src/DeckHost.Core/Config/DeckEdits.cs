using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeckHost.Core.Config;

/// <summary>An action the layout editor can put on a tile.</summary>
public sealed record ActionChoice(string Id, string Label, string Group);

/// <summary>
/// Pure edits for the Tray layout editor (SPEC §2). Each returns a new <see cref="DeckConfig"/>; nothing is written
/// until <see cref="DeckConfigService.Save"/> validates the result with the same rules as a hand-edited file.
/// </summary>
public static class DeckEdits
{
    public const int Slots = 12;
    public const int MaxLabel = 12;
    public const int MaxProfileName = 24;

    /// <summary>
    /// Actions that make sense on a tile: mixer actions need a session key (the MIXER tab has those) and
    /// debug.* is for the debug page only.
    /// </summary>
    public static bool UsableOnTile(string actionId) =>
        !actionId.StartsWith("mixer.", StringComparison.Ordinal) && !actionId.StartsWith("debug.", StringComparison.Ordinal);

    public static string FitLabel(string label)
    {
        var t = label.Trim();
        return t.Length <= MaxLabel ? t : t[..MaxLabel].TrimEnd();
    }

    public static DeckProfile Profile(DeckConfig deck, string profileId) =>
        deck.Profiles.FirstOrDefault(p => p.Id == profileId) ?? throw new ArgumentException($"No profile '{profileId}'.", nameof(profileId));

    public static DeckTile? Tile(DeckConfig deck, string profileId, int slot) =>
        Profile(deck, profileId).Tiles.FirstOrDefault(t => t.Slot == slot);

    public static DeckConfig SetTile(DeckConfig deck, string profileId, int slot, string label, string action,
        string? icon = null, string? color = null, string? target = null)
    {
        CheckSlot(slot);
        var fitted = FitLabel(label);
        if (fitted.Length == 0) throw new ArgumentException("A tile needs a label.", nameof(label));
        return MapTiles(deck, profileId, tiles => tiles.Where(t => t.Slot != slot)
            .Append(new DeckTile(slot, fitted, action, NullIfBlank(icon), NullIfBlank(color), NullIfBlank(target))));
    }

    public static DeckConfig SetTileStyle(DeckConfig deck, string profileId, int slot, string? icon, string? color, string? target)
    {
        CheckSlot(slot);
        return MapTiles(deck, profileId, tiles => tiles.Select(t =>
            t.Slot == slot ? t with { Icon = NullIfBlank(icon), Color = NullIfBlank(color), Target = NullIfBlank(target) } : t));
    }

    /// <summary>Creates the editable "tools" profile with clean, non-duplicate defaults if it doesn't exist yet.</summary>
    public static DeckConfig EnsureToolsProfile(DeckConfig deck, IReadOnlySet<string> knownActions)
    {
        if (deck.Profiles.Any(p => p.Id == "tools")) return deck;
        (string Label, string Action)[] seed =
        [
            ("Focus", "pomodoro.toggle"),
            ("Reset", "pomodoro.reset"),
            ("Skip", "pomodoro.skip"),
            ("Clear Clip", "clipboard.clear"),
            ("Prev Desk", "desktop.prev"),
            ("Next Desk", "desktop.next"),
            ("New Desk", "desktop.new"),
            ("Next Screen", "window.nextMonitor"),
            ("Lock PC", "power.lock"),
            ("Sleep", "power.sleep"),
            ("Display Off", "power.displayOff"),
            ("AI Usage", "ai.status"),
        ];
        var tiles = new List<DeckTile>();
        var slot = 0;
        foreach (var (label, action) in seed)
        {
            if (knownActions.Contains(action)) tiles.Add(new DeckTile(slot, label, action));
            slot++;
        }
        return deck with { Profiles = [.. deck.Profiles, new DeckProfile("tools", "Tools", tiles)] };
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public static DeckConfig ClearTile(DeckConfig deck, string profileId, int slot)
    {
        CheckSlot(slot);
        return MapTiles(deck, profileId, tiles => tiles.Where(t => t.Slot != slot));
    }

    /// <summary>Drag and drop: the two slots trade places (either may be empty).</summary>
    public static DeckConfig SwapTiles(DeckConfig deck, string profileId, int a, int b)
    {
        CheckSlot(a);
        CheckSlot(b);
        if (a == b) return deck;
        return MapTiles(deck, profileId, tiles => tiles.Select(t =>
            t.Slot == a ? t with { Slot = b } : t.Slot == b ? t with { Slot = a } : t));
    }

    /// <summary>Adds an empty profile (or a copy of <paramref name="copyFrom"/>); returns the new deck and the new id.</summary>
    public static (DeckConfig Deck, string Id) AddProfile(DeckConfig deck, string name, string? copyFrom = null)
    {
        var fitted = CheckName(name);
        var id = UniqueId(deck, fitted);
        var tiles = copyFrom is null ? [] : Profile(deck, copyFrom).Tiles;
        return (deck with { Profiles = [.. deck.Profiles, new DeckProfile(id, fitted, tiles)] }, id);
    }

    /// <summary>Renames the display name only; the id stays, so auto-switch rules keep working.</summary>
    public static DeckConfig RenameProfile(DeckConfig deck, string profileId, string name)
    {
        var fitted = CheckName(name);
        Profile(deck, profileId);
        return deck with { Profiles = deck.Profiles.Select(p => p.Id == profileId ? p with { Name = fitted } : p).ToList() };
    }

    /// <summary>Removes a profile and the auto-switch rules (and folder targets) that pointed at it. The default profile can't be removed.</summary>
    public static DeckConfig DeleteProfile(DeckConfig deck, string profileId)
    {
        Profile(deck, profileId);
        if (profileId == deck.DefaultProfile) throw new InvalidOperationException("The default profile can't be deleted. Make another profile the default first.");
        return deck with
        {
            Profiles = deck.Profiles
                .Where(p => p.Id != profileId)
                .Select(p => p with
                {
                    Tiles = p.Tiles.Select(t => t.Target == profileId ? t with { Target = null } : t).ToList(),
                })
                .ToList(),
            AppProfiles = (deck.AppProfiles ?? []).Where(m => m.Profile != profileId).ToList(),
        };
    }

    public static DeckConfig SetDefault(DeckConfig deck, string profileId)
    {
        Profile(deck, profileId);
        return deck with { DefaultProfile = profileId };
    }

    public static DeckConfig SetRules(DeckConfig deck, IEnumerable<AppProfileMapping> rules) =>
        deck with { AppProfiles = rules.ToList() };

    /// <summary>"Video Calls" → "video-calls"; made unique with -2, -3...</summary>
    public static string UniqueId(DeckConfig deck, string name)
    {
        var sb = new StringBuilder();
        foreach (var c in name.ToLowerInvariant())
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        var stem = sb.ToString().Trim('-');
        if (stem.Length == 0) stem = "profile";
        if (stem.Length > 40) stem = stem[..40].TrimEnd('-');
        var taken = deck.Profiles.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        var id = stem;
        for (var n = 2; taken.Contains(id); n++) id = $"{stem}-{n}";
        return id;
    }

    private static DeckConfig MapTiles(DeckConfig deck, string profileId, Func<IEnumerable<DeckTile>, IEnumerable<DeckTile>> change)
    {
        Profile(deck, profileId);
        return deck with
        {
            Profiles = deck.Profiles.Select(p => p.Id == profileId
                ? p with { Tiles = change(p.Tiles).OrderBy(t => t.Slot).ToList() }
                : p).ToList(),
        };
    }

    private static void CheckSlot(int slot)
    {
        if (slot is < 0 or >= Slots) throw new ArgumentOutOfRangeException(nameof(slot));
    }

    private static string CheckName(string name)
    {
        var t = name.Trim();
        if (t.Length == 0 || t.Length > MaxProfileName) throw new ArgumentException($"Profile names are 1-{MaxProfileName} characters.", nameof(name));
        return t;
    }

    private static readonly JsonSerializerOptions WriteOptions = new(JsonFile.Options)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>deck.json text as the editor writes it (indented, no null fields).</summary>
    public static string Serialize(DeckConfig deck) => JsonSerializer.Serialize(deck, WriteOptions) + Environment.NewLine;
}
