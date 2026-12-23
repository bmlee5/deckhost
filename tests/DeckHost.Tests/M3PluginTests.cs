using System.Text.Json;
using DeckHost.Core.Config;
using DeckHost.Core.Platform;
using DeckHost.Core.Plugins;
using DeckHost.Core.Plugins.BuiltIn;

namespace DeckHost.Tests;

internal sealed class FakeForegroundEvents : IForegroundEvents
{
    public event Action? ForegroundChanged;
    public event Action? TitleChanged;
    public void Raise() => ForegroundChanged?.Invoke();
    public void RaiseTitle() => TitleChanged?.Invoke();
}

public sealed class TitleProfileTests : IDisposable
{
    private const string Deck = """
        {
          "version": 1,
          "defaultProfile": "default",
          "profiles": [
            { "id": "default", "name": "Default", "tiles": [] },
            { "id": "meeting", "name": "Meeting", "tiles": [] },
            { "id": "browse", "name": "Browse", "tiles": [] }
          ],
          "appProfiles": [
            { "exe": "chrome.exe", "profile": "browse" },
            { "exe": "chrome.exe", "title": "Meet - ", "profile": "meeting" },
            { "title": "Zoom Meeting", "profile": "meeting" }
          ]
        }
        """;

    private readonly string _dir = TempDir.Create();
    private readonly DeckConfigService _deck;
    private readonly FakeProbe _probe = new();
    private readonly FakeForegroundEvents _events = new();
    private readonly PluginHarness _h;

    public TitleProfileTests()
    {
        var path = Path.Combine(_dir, "deck.json");
        File.WriteAllText(path, Deck);
        _deck = new DeckConfigService(path, () => new HashSet<string>());
        Assert.True(_deck.Reload().Ok);
        _probe.Info = new ForegroundInfo(1, 1, "explorer.exe", false);
        _h = new PluginHarness(new ProfilePlugin(_deck, _events, _probe));
    }

    public void Dispose()
    {
        _h.Dispose();
        TempDir.Delete(_dir);
    }

    private string Active => _h.State("profile").GetProperty("active").GetString()!;

    private void Front(string exe, string? title)
    {
        _probe.Info = new ForegroundInfo(_probe.Info.Hwnd + 1, 7, exe, false);
        _probe.Title = title;
        _events.Raise();
        _h.Time.Advance(ProfilePlugin.Debounce);
    }

    [Theory]
    [InlineData("Meet - abc-defg-hij - Google Chrome")]
    [InlineData("Meet \u2013 abc-defg-hij - Google Chrome")]   // en dash, as Meet writes it
    [InlineData("MEET \u2014 abc-defg-hij")]
    public void Title_rule_beats_the_exe_rule_with_any_dash_and_case(string title)
    {
        Front("chrome.exe", title);
        Assert.Equal("meeting", Active);
    }

    [Theory]
    [InlineData("chrome.exe", "Meeting notes - Google Docs - Google Chrome", "browse")]
    [InlineData("chrome.exe", "Google Meet - Google Chrome", "meeting")]   // the lobby counts: you're about to join
    [InlineData("chrome.exe", "Meetup - Google Chrome", "browse")]
    [InlineData("chrome.exe", null, "browse")]
    [InlineData("msedge.exe", "Meet - abc-defg-hij", "default")]          // exe must match too
    [InlineData("Zoom.exe", "Zoom Meeting", "meeting")]                    // title-only rule: any exe
    [InlineData("notepad.exe", "zoom meeting notes.txt - Notepad", "meeting")]
    public void Rules_match_as_documented(string exe, string? title, string expected)
    {
        Front(exe, title);
        Assert.Equal(expected, Active);
    }

    [Fact]
    public void Tab_switch_inside_the_same_window_switches_after_the_debounce()
    {
        Front("chrome.exe", "Inbox - Gmail - Google Chrome");
        Assert.Equal("browse", Active);

        _probe.Title = "Meet \u2013 abc-defg-hij - Google Chrome";
        _events.RaiseTitle();
        _h.Time.Advance(ProfilePlugin.Debounce - TimeSpan.FromMilliseconds(1));
        Assert.Equal("browse", Active);
        _h.Time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal("meeting", Active);
    }

    [Fact]
    public void A_title_that_keeps_changing_does_not_postpone_the_switch()
    {
        Front("chrome.exe", "Inbox - Gmail - Google Chrome");
        _probe.Title = "Meet - abc-defg-hij";
        for (var i = 0; i < 5; i++)
        {
            _events.RaiseTitle();
            _h.Time.Advance(TimeSpan.FromMilliseconds(50));
        }
        Assert.Equal("meeting", Active);
    }

    [Fact]
    public void Window_titles_never_reach_the_tablet()
    {
        Front("chrome.exe", "Meet - secret-room - Google Chrome");
        Assert.DoesNotContain("secret", _h.State("profile").GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Without_title_rules_titles_are_never_read_and_title_events_are_ignored()
    {
        File.WriteAllText(_deck.FilePath, """
            { "version": 1, "defaultProfile": "default",
              "profiles": [ { "id": "default", "name": "Default", "tiles": [] } ],
              "appProfiles": [ { "exe": "Zoom.exe", "profile": "default" } ] }
            """);
        Assert.True(_deck.Reload().Ok);
        var reads = _probe.Reads;
        _probe.TitleReads = 0;
        _events.RaiseTitle();
        _h.Time.Advance(ProfilePlugin.Debounce);
        Front("chrome.exe", "anything");
        Assert.Equal(0, _probe.TitleReads);
        Assert.Equal(reads + 1, _probe.Reads);   // only the real foreground change was probed
    }

    [Theory]
    [InlineData("""{ "profile": "default" }""")]                                    // neither exe nor title
    [InlineData("""{ "title": "x", "profile": "default" }""")]                      // too short
    [InlineData("""{ "exe": "chrome.exe", "title": "Meet", "profile": "nope" }""")]
    public void Bad_title_rules_are_rejected(string rule)
    {
        var json = $$"""
            { "version": 1, "defaultProfile": "default",
              "profiles": [ { "id": "default", "name": "Default", "tiles": [] } ],
              "appProfiles": [ {{rule}} ] }
            """;
        Assert.False(DeckConfigLoader.Load(json, new HashSet<string>()).Ok);
    }

    [Fact]
    public void Same_exe_with_and_without_a_title_is_not_a_duplicate_but_a_repeat_is()
    {
        Assert.True(_deck.Reload().Ok);
        var dup = Deck.Replace("""{ "title": "Zoom Meeting", "profile": "meeting" }""",
            """{ "title": "Zoom Meeting", "profile": "meeting" }, { "title": "zoom meeting", "profile": "browse" }""");
        var r = DeckConfigLoader.Load(dup, new HashSet<string>());
        Assert.False(r.Ok);
        Assert.Contains(r.Errors, e => e.Contains("mapped twice"));
    }
}

public sealed class ProfilePluginTests : IDisposable
{
    private const string Deck = """
        {
          "version": 1,
          "defaultProfile": "default",
          "profiles": [
            { "id": "default", "name": "Default", "tiles": [] },
            { "id": "code", "name": "Coding", "tiles": [] },
            { "id": "zoom", "name": "Meetings", "tiles": [] }
          ],
          "appProfiles": [ { "exe": "Code.exe", "profile": "code" }, { "exe": "Zoom.exe", "profile": "zoom" } ]
        }
        """;

    private readonly string _dir = TempDir.Create();
    private readonly DeckConfigService _deck;
    private readonly FakeProbe _probe = new();
    private readonly FakeForegroundEvents _events = new();
    private readonly PluginHarness _h;
    private readonly ProfilePlugin _plugin;

    public ProfilePluginTests()
    {
        var path = Path.Combine(_dir, "deck.json");
        File.WriteAllText(path, Deck);
        _deck = new DeckConfigService(path, () => new HashSet<string>());
        Assert.True(_deck.Reload().Ok);
        _probe.Info = new ForegroundInfo(1, 1, "explorer.exe", false);
        _plugin = new ProfilePlugin(_deck, _events, _probe);
        _h = new PluginHarness(_plugin);
    }

    public void Dispose()
    {
        _h.Dispose();
        TempDir.Delete(_dir);
    }

    private string Active => _h.State("profile").GetProperty("active").GetString()!;

    private void SwitchTo(string exe, bool elevated = false)
    {
        _probe.Info = new ForegroundInfo(_probe.Info.Hwnd + 1, 7, exe, elevated);
        _events.Raise();
    }

    [Fact]
    public void Unmapped_app_uses_the_default_profile()
    {
        Assert.Equal("default", Active);
        Assert.Equal("explorer.exe", _h.State("profile").GetProperty("exe").GetString());
    }

    [Fact]
    public void Mapping_is_case_insensitive_and_debounced_200ms()
    {
        SwitchTo("code.EXE");
        Assert.Equal("default", Active);
        _h.Time.Advance(TimeSpan.FromMilliseconds(199));
        Assert.Equal("default", Active);
        _h.Time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal("code", Active);
    }

    [Fact]
    public void Rapid_alt_tab_only_lands_on_the_final_window()
    {
        SwitchTo("Code.exe");
        _h.Time.Advance(TimeSpan.FromMilliseconds(100));
        SwitchTo("Zoom.exe");
        _h.Time.Advance(TimeSpan.FromMilliseconds(100));
        Assert.Equal("default", Active); // the first switch never fired
        _h.Time.Advance(TimeSpan.FromMilliseconds(100));
        Assert.Equal("zoom", Active);
    }

    [Fact]
    public void Elevated_foreground_falls_back_to_default_and_is_flagged()
    {
        SwitchTo("Code.exe", elevated: true);
        _h.Time.Advance(ProfilePlugin.Debounce);
        var s = _h.State("profile");
        Assert.Equal("default", s.GetProperty("active").GetString());
        Assert.True(s.GetProperty("elevated").GetBoolean());
    }

    [Fact]
    public async Task Lock_pins_the_profile_until_unlocked()
    {
        SwitchTo("Code.exe");
        _h.Time.Advance(ProfilePlugin.Debounce);
        var r = await _plugin.ExecuteAsync("profile.lock", null, CancellationToken.None);
        Assert.True(r.Ok);
        Assert.True(_h.State("profile").GetProperty("locked").GetBoolean());

        SwitchTo("Zoom.exe");
        _h.Time.Advance(ProfilePlugin.Debounce);
        Assert.Equal("code", Active);

        await _plugin.ExecuteAsync("profile.lock", null, CancellationToken.None);
        Assert.Equal("zoom", Active);
        Assert.False(_h.State("profile").GetProperty("locked").GetBoolean());
    }

    [Fact]
    public void Deck_reload_recomputes_the_mapping()
    {
        SwitchTo("Code.exe");
        _h.Time.Advance(ProfilePlugin.Debounce);
        Assert.Equal("code", Active);

        File.WriteAllText(_deck.FilePath, Deck.Replace("\"Code.exe\", \"profile\": \"code\"", "\"Code.exe\", \"profile\": \"zoom\""));
        Assert.True(_deck.Reload().Ok);
        Assert.Equal("zoom", Active);
    }

    [Fact]
    public void Profile_lock_is_allowed_while_the_pc_is_locked()
    {
        Assert.All(_plugin.Actions, a => Assert.True(a.AllowedWhenLocked));
        Assert.Contains(_plugin.Actions, a => a.Id == "profile.lock" && a.AllowedWhenLocked);
    }
}

internal sealed class FakeMic : IMicController
{
    public bool Available = true;
    public bool Muted;
    public int SetCalls;
    public event Action? Changed;
    public MicState Read() => new(Available, Muted, Available ? "Headset Mic" : null);
    public void SetMute(bool mute) { SetCalls++; Muted = mute; }
    public void External(bool mute) { Muted = mute; Changed?.Invoke(); }
    public void Dispose() { }
}

public sealed class MicPluginTests
{
    private readonly FakeMic _mic = new();

    [Fact]
    public async Task Toggle_mute_unmute_and_idempotence()
    {
        var plugin = new MicPlugin(() => _mic);
        using var h = new PluginHarness(plugin);
        Assert.False(h.State("mic").GetProperty("muted").GetBoolean());

        await plugin.ExecuteAsync("mic.toggle", null, CancellationToken.None);
        Assert.True(h.State("mic").GetProperty("muted").GetBoolean());
        await plugin.ExecuteAsync("mic.mute", null, CancellationToken.None);
        Assert.True(_mic.Muted);
        await plugin.ExecuteAsync("mic.unmute", null, CancellationToken.None);
        Assert.False(h.State("mic").GetProperty("muted").GetBoolean());
        Assert.All(plugin.Actions, a => Assert.True(a.AllowedWhenLocked));
    }

    [Fact]
    public void Mute_changes_made_elsewhere_are_published()
    {
        var plugin = new MicPlugin(() => _mic);
        using var h = new PluginHarness(plugin);
        _mic.External(true);
        Assert.True(h.State("mic").GetProperty("muted").GetBoolean());
        Assert.Equal("Headset Mic", h.State("mic").GetProperty("device").GetString());
    }

    [Fact]
    public async Task No_microphone_is_reported_not_crashed()
    {
        _mic.Available = false;
        var plugin = new MicPlugin(() => _mic);
        using var h = new PluginHarness(plugin);
        Assert.False(h.State("mic").GetProperty("available").GetBoolean());
        Assert.Equal(ResultCodes.Missing, (await plugin.ExecuteAsync("mic.toggle", null, CancellationToken.None)).Code);
        Assert.Equal(0, _mic.SetCalls);
    }

    [Fact]
    public async Task Broken_audio_stack_degrades_to_unsupported()
    {
        var plugin = new MicPlugin(() => throw new InvalidOperationException("no audio"));
        using var h = new PluginHarness(plugin);
        Assert.False(h.State("mic").GetProperty("available").GetBoolean());
        Assert.Equal(ResultCodes.Unsupported, (await plugin.ExecuteAsync("mic.toggle", null, CancellationToken.None)).Code);
    }
}

internal sealed class FakeMixer : IMixerController
{
    public readonly Dictionary<string, (string Name, float Volume, bool Muted)> Entries = new()
    {
        ["master"] = ("Master", 0.5f, false),
        ["chrome"] = ("Google Chrome", 0.95f, false),
    };
    public int Reads;
    public IReadOnlyList<MixerEntry> Read()
    {
        Interlocked.Increment(ref Reads);
        return Entries.Select(e => new MixerEntry(e.Key, e.Value.Name, e.Value.Volume, e.Value.Muted)).ToArray();
    }
    public bool SetVolume(string key, float volume)
    {
        if (!Entries.TryGetValue(key, out var e)) return false;
        Entries[key] = e with { Volume = volume };
        return true;
    }
    public bool SetMute(string key, bool muted)
    {
        if (!Entries.TryGetValue(key, out var e)) return false;
        Entries[key] = e with { Muted = muted };
        return true;
    }
    public void Dispose() { }
}

public sealed class MixerPluginTests
{
    private readonly FakeMixer _mixer = new();

    private static JsonElement Args(string key) => JsonSerializer.SerializeToElement(new { key });

    private static JsonElement Entry(PluginHarness h, string key) =>
        h.State("mixer").GetProperty("entries").EnumerateArray().First(e => e.GetProperty("key").GetString() == key);

    [Fact]
    public async Task Up_and_down_step_10_percent_and_clamp()
    {
        var plugin = new MixerPlugin(() => _mixer);
        using var h = new PluginHarness(plugin);

        await plugin.ExecuteAsync("mixer.up", Args("chrome"), CancellationToken.None);
        Assert.Equal(100, Entry(h, "chrome").GetProperty("volume").GetInt32());
        await plugin.ExecuteAsync("mixer.up", Args("chrome"), CancellationToken.None);
        Assert.Equal(100, Entry(h, "chrome").GetProperty("volume").GetInt32());

        for (var i = 0; i < 7; i++) await plugin.ExecuteAsync("mixer.down", Args("master"), CancellationToken.None);
        Assert.Equal(0, Entry(h, "master").GetProperty("volume").GetInt32());
    }

    [Fact]
    public async Task Mute_toggles_and_volume_up_unmutes()
    {
        var plugin = new MixerPlugin(() => _mixer);
        using var h = new PluginHarness(plugin);
        await plugin.ExecuteAsync("mixer.mute", Args("master"), CancellationToken.None);
        Assert.True(Entry(h, "master").GetProperty("muted").GetBoolean());
        await plugin.ExecuteAsync("mixer.up", Args("master"), CancellationToken.None);
        Assert.False(Entry(h, "master").GetProperty("muted").GetBoolean());
        Assert.Equal(60, Entry(h, "master").GetProperty("volume").GetInt32());
    }

    [Fact]
    public async Task Bad_or_unknown_keys_are_refused()
    {
        var plugin = new MixerPlugin(() => _mixer);
        using var h = new PluginHarness(plugin);
        Assert.Equal(ResultCodes.BadArgs, (await plugin.ExecuteAsync("mixer.up", null, CancellationToken.None)).Code);
        Assert.Equal(ResultCodes.BadArgs, (await plugin.ExecuteAsync("mixer.up", JsonSerializer.SerializeToElement(new { key = 5 }), CancellationToken.None)).Code);
        Assert.Equal(ResultCodes.Missing, (await plugin.ExecuteAsync("mixer.up", Args("spotify"), CancellationToken.None)).Code);
    }

    [Fact]
    public void Polls_every_second_and_publishes_only_changes()
    {
        var plugin = new MixerPlugin(() => _mixer);
        using var h = new PluginHarness(plugin);
        var seq = h.Runtime.Hub.Seq;

        h.Time.Advance(TimeSpan.FromSeconds(3));
        Assert.True(_mixer.Reads >= 4);
        Assert.Equal(seq, h.Runtime.Hub.Seq); // nothing changed → no deltas

        _mixer.Entries["spotify"] = ("Spotify", 0.3f, false);
        h.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(seq + 1, h.Runtime.Hub.Seq);
        Assert.Equal(30, Entry(h, "spotify").GetProperty("volume").GetInt32());
    }
}

internal sealed class FakeMedia : IMediaController
{
    public MediaState State = new(true, "Song", "Artist", "Spotify", false, true, true);
    public List<string> Calls { get; } = [];
    public event Action? Changed;
    public Task<MediaState> ReadAsync() => Task.FromResult(State);
    public Task<bool> PlayPauseAsync() { Calls.Add("pp"); State = State with { Playing = !State.Playing }; return Task.FromResult(true); }
    public Task<bool> NextAsync() { Calls.Add("next"); return Task.FromResult(State.CanNext); }
    public Task<bool> PreviousAsync() { Calls.Add("prev"); return Task.FromResult(State.CanPrevious); }
    public void External(MediaState s) { State = s; Changed?.Invoke(); }
    public void Dispose() { }
}

public sealed class MediaPluginTests
{
    [Fact]
    public async Task Transport_controls_and_now_playing()
    {
        var media = new FakeMedia();
        var plugin = new MediaPlugin(() => Task.FromResult<IMediaController>(media));
        using var h = new PluginHarness(plugin);
        await plugin.Ready;
        Assert.Equal("Song", h.State("media").GetProperty("title").GetString());

        Assert.True((await plugin.ExecuteAsync("media.playPause", null, CancellationToken.None)).Ok);
        Assert.True(h.State("media").GetProperty("playing").GetBoolean());
        await plugin.ExecuteAsync("media.next", null, CancellationToken.None);
        await plugin.ExecuteAsync("media.prev", null, CancellationToken.None);
        Assert.Equal(["pp", "next", "prev"], media.Calls);
        Assert.All(plugin.Actions, a => Assert.True(a.AllowedWhenLocked));
    }

    [Fact]
    public async Task Track_changes_are_published()
    {
        var media = new FakeMedia();
        var plugin = new MediaPlugin(() => Task.FromResult<IMediaController>(media));
        using var h = new PluginHarness(plugin);
        await plugin.Ready;
        media.External(media.State with { Title = "Next song" });
        await Eventually.TrueAsync(() => h.State("media").GetProperty("title").GetString() == "Next song");
    }

    [Fact]
    public async Task Missing_smtc_is_unavailable_and_unsupported()
    {
        var plugin = new MediaPlugin(() => throw new InvalidOperationException("no smtc"));
        using var h = new PluginHarness(plugin);
        await plugin.Ready;
        Assert.False(h.State("media").GetProperty("available").GetBoolean());
        Assert.Equal(ResultCodes.Unsupported, (await plugin.ExecuteAsync("media.next", null, CancellationToken.None)).Code);
    }

    [Theory]
    [InlineData("Spotify.exe", "Spotify")]
    [InlineData("Microsoft.ZuneMusic_8wekyb3d8bbwe!Microsoft.ZuneMusic", "ZuneMusic")]
    [InlineData("chrome", "chrome")]
    [InlineData(null, null)]
    public void App_names_are_readable(string? aumid, string? expected) => Assert.Equal(expected, SmtcMedia.AppName(aumid));
}

/// <summary>Read-only checks against the real Windows APIs: nothing is muted, sent or written.</summary>
public sealed class RealPlatformSmokeTests
{
    [Fact]
    public void Foreground_probe_reads_a_window()
    {
        var fg = new WindowsForegroundProbe().Current();
        Assert.True(fg.Hwnd == 0 || fg.ProcessId != 0);
    }

    [Fact]
    public void Wasapi_mic_and_mixer_read_without_throwing()
    {
        using var mic = new WasapiMic();
        var state = mic.Read();
        Assert.True(!state.Available || state.Device is not null);

        using var mixer = new WasapiMixer();
        var entries = mixer.Read();
        Assert.True(entries.Count == 0 || entries[0].Key == WasapiMixer.MasterKey);
        Assert.All(entries, e => Assert.InRange(e.Volume, 0f, 1f));
        Assert.Equal(entries.Count, entries.Select(e => e.Key).Distinct().Count());
    }

    [Fact]
    public async Task Smtc_reads_without_throwing()
    {
        using var media = await SmtcMedia.CreateAsync();
        var s = await media.ReadAsync();
        Assert.True(s.Available || s.Title is null);
    }

    [Fact]
    public void Foreground_watcher_starts_and_stops_cleanly()
    {
        using var watcher = new ForegroundWatcher();
    }
}