using System.Text.Json;
using DeckHost.Core.Config;
using DeckHost.Core.Platform;

namespace DeckHost.Core.Plugins.BuiltIn;

/// <summary>
/// Auto-profile (SPEC §3.4): the foreground exe (and, for title rules, its window title) picks a profile from deck.json
/// appProfiles, debounced 200 ms so Alt+Tab flicks don't thrash the tablet. Titles are matched and dropped: never published. An elevated foreground can't be read reliably (and can't receive
/// injection), so it falls back to the default profile with elevated = true. profile.lock pins the current one.
/// </summary>
public sealed class ProfilePlugin : DeckPluginBase
{
    public static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(200);
    private readonly DeckConfigService _deck;
    private readonly IForegroundEvents _events;
    private readonly IForegroundProbe _probe;
    private readonly object _gate = new();
    private ITimer? _debounce;
    private bool _locked;
    private string _active = "default";
    private string? _exe;
    private bool _elevated;
    private int _pending;   // 1 while a debounced recompute is scheduled

    public ProfilePlugin(DeckConfigService deck, IForegroundEvents events, IForegroundProbe probe)
    {
        _deck = deck;
        _events = events;
        _probe = probe;
    }

    public override PluginManifest Manifest { get; } = new("profile", "Profiles");
    public override IReadOnlyList<string> StateTopics { get; } = ["profile"];

    public override IReadOnlyList<DeckActionInfo> Actions { get; } =
        [new("profile.lock", "Lock profile", AllowedWhenLocked: true)];

    protected override void OnInitialize()
    {
        _events.ForegroundChanged += OnForeground;
        _events.TitleChanged += OnTitle;
        _deck.Reloaded += OnDeckReloaded;
        _debounce = Context.Time.CreateTimer(_ => Recompute(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        Recompute();
    }

    private void OnForeground()
    {
        Volatile.Write(ref _pending, 1);
        _debounce?.Change(Debounce, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Title changes only matter with title rules, and a chatty title must not postpone the switch forever.</summary>
    private void OnTitle()
    {
        if (!HasTitleRules(_deck.Current)) return;
        if (Interlocked.Exchange(ref _pending, 1) == 0) _debounce?.Change(Debounce, Timeout.InfiniteTimeSpan);
    }

    private static bool HasTitleRules(DeckConfig deck) => deck.AppProfiles?.Any(m => m.Title is not null) == true;

    private void OnDeckReloaded(DeckConfig _) => Recompute();

    internal void Recompute()
    {
        Volatile.Write(ref _pending, 0);
        ForegroundInfo fg;
        try { fg = _probe.Current(); }
        catch (Exception) { fg = new ForegroundInfo(0, 0, null, false); }
        string? title = null;
        if (!fg.Elevated && HasTitleRules(_deck.Current))
        {
            try { title = _probe.WindowTitle(fg.Hwnd); }
            catch (Exception) { title = null; }
        }

        lock (_gate)
        {
            var deck = _deck.Current;
            if (!_locked)
            {
                _exe = fg.ExeName;
                _elevated = fg.Elevated;
                _active = Resolve(deck, fg, title);
            }
            else if (deck.Profiles.All(p => p.Id != _active))
            {
                _active = deck.DefaultProfile; // the pinned profile was removed from deck.json
            }
            PublishLocked();
        }
    }

    /// <summary>Title rules first (they're more specific), then exe-only rules; first match in file order wins.</summary>
    internal static string Resolve(DeckConfig deck, ForegroundInfo fg, string? title = null)
    {
        if (fg.Elevated) return deck.DefaultProfile;
        var rules = deck.AppProfiles ?? [];
        var normalized = string.IsNullOrEmpty(title) ? null : NormalizeTitle(title);
        var match = normalized is null ? null : rules.FirstOrDefault(m =>
            m.Title is not null && ExeMatches(m, fg) && normalized.Contains(NormalizeTitle(m.Title), StringComparison.Ordinal));
        match ??= string.IsNullOrEmpty(fg.ExeName) ? null : rules.FirstOrDefault(m => m.Title is null && ExeMatches(m, fg));
        return match is not null && deck.Profiles.Any(p => p.Id == match.Profile) ? match.Profile : deck.DefaultProfile;
    }

    private static bool ExeMatches(AppProfileMapping m, ForegroundInfo fg) =>
        m.Exe is null || string.Equals(m.Exe, fg.ExeName, StringComparison.OrdinalIgnoreCase);

    /// <summary>Case-insensitive, and every dash or minus counts as '-': apps write "Meet – x" with an en dash.</summary>
    internal static string NormalizeTitle(string s)
    {
        var chars = s.ToLowerInvariant().ToCharArray();
        for (var i = 0; i < chars.Length; i++)
            if (chars[i] is '\u2010' or '\u2011' or '\u2012' or '\u2013' or '\u2014' or '\u2015' or '\u2212') chars[i] = '-';
        return new string(chars);
    }


    private void PublishLocked() =>
        PublishIfChanged("profile", new { active = _active, exe = _exe, elevated = _elevated, locked = _locked });

    public override Task<ActionResult> ExecuteAsync(string actionId, JsonElement? args, CancellationToken ct)
    {
        if (actionId != "profile.lock") return Task.FromResult(ActionResult.Fail(ResultCodes.UnknownAction));
        bool nowLocked;
        lock (_gate)
        {
            _locked = !_locked;
            nowLocked = _locked;
        }
        if (nowLocked)
            lock (_gate) PublishLocked();
        else
            Recompute(); // unlocking jumps straight to whatever is in front now
        return Task.FromResult(ActionResult.Success(new { locked = nowLocked }));
    }

    public override void Dispose()
    {
        _events.ForegroundChanged -= OnForeground;
        _events.TitleChanged -= OnTitle;
        _deck.Reloaded -= OnDeckReloaded;
        _debounce?.Dispose();
    }
}
