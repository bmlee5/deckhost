using DeckHost.Core.Config;
using DeckHost.Core.Plugins.BuiltIn;
using Xunit;

namespace DeckHost.Tests;

public sealed class DeckEditTests : IDisposable
{
    private const string Json = """
        {
          // hand-written comment (lost on save; the file is kept as deck.backup.json)
          "version": 1,
          "defaultProfile": "default",
          "profiles": [
            { "id": "default", "name": "Default", "tiles": [
              { "slot": 0, "label": "Mic", "action": "mic.toggle" },
              { "slot": 4, "label": "Chrome", "action": "app.chrome" }
            ] },
            { "id": "meeting", "name": "Meeting", "tiles": [ { "slot": 0, "label": "Mic", "action": "mic.toggle" } ] }
          ],
          "appProfiles": [
            { "exe": "Zoom.exe", "profile": "meeting" },
            { "exe": "chrome.exe", "title": "Meet - ", "profile": "meeting" }
          ]
        }
        """;

    private static readonly HashSet<string> Known = ["mic.toggle", "app.chrome", "media.playPause", "power.lock"];
    private readonly string _dir = TempDir.Create();
    private readonly DeckConfigService _service;

    public DeckEditTests()
    {
        File.WriteAllText(Path.Combine(_dir, "deck.json"), Json);
        _service = new DeckConfigService(Path.Combine(_dir, "deck.json"), () => Known);
        Assert.True(_service.Reload().Ok);
    }

    public void Dispose() => TempDir.Delete(_dir);

    private DeckConfig Deck => _service.Current;

    [Fact]
    public void Set_clear_and_swap_tiles_keep_slots_sorted()
    {
        var d = DeckEdits.SetTile(Deck, "default", 2, "  Play/Pause  ", "media.playPause");
        Assert.Equal([0, 2, 4], DeckEdits.Profile(d, "default").Tiles.Select(t => t.Slot));
        Assert.Equal("Play/Pause", DeckEdits.Tile(d, "default", 2)!.Label);

        d = DeckEdits.SetTile(d, "default", 2, "A very long tile label", "power.lock");
        Assert.Equal("A very long", DeckEdits.Tile(d, "default", 2)!.Label);   // cut to 12 and trimmed
        Assert.Equal("power.lock", DeckEdits.Tile(d, "default", 2)!.Action);

        d = DeckEdits.SwapTiles(d, "default", 0, 4);
        Assert.Equal("Chrome", DeckEdits.Tile(d, "default", 0)!.Label);
        Assert.Equal("Mic", DeckEdits.Tile(d, "default", 4)!.Label);

        d = DeckEdits.SwapTiles(d, "default", 4, 11);                          // onto an empty slot = move
        Assert.Null(DeckEdits.Tile(d, "default", 4));
        Assert.Equal("Mic", DeckEdits.Tile(d, "default", 11)!.Label);

        d = DeckEdits.ClearTile(d, "default", 11);
        Assert.Equal([0, 2], DeckEdits.Profile(d, "default").Tiles.Select(t => t.Slot));
        Assert.Single(DeckEdits.Profile(d, "meeting").Tiles);                  // other profiles untouched
    }

    [Fact]
    public void Bad_edits_throw()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => DeckEdits.SetTile(Deck, "default", 12, "X", "mic.toggle"));
        Assert.Throws<ArgumentException>(() => DeckEdits.SetTile(Deck, "default", 1, "   ", "mic.toggle"));
        Assert.Throws<ArgumentException>(() => DeckEdits.SetTile(Deck, "nope", 1, "X", "mic.toggle"));
        Assert.Throws<ArgumentException>(() => DeckEdits.AddProfile(Deck, new string('x', 25)));
        Assert.Throws<InvalidOperationException>(() => DeckEdits.DeleteProfile(Deck, "default"));
    }

    [Fact]
    public void Profiles_get_unique_slug_ids_and_renames_keep_the_id()
    {
        var (d, id) = DeckEdits.AddProfile(Deck, "Video Calls!");
        Assert.Equal("video-calls", id);
        (d, var id2) = DeckEdits.AddProfile(d, "video calls");
        Assert.Equal("video-calls-2", id2);
        (d, var id3) = DeckEdits.AddProfile(d, "회의");                          // no ASCII letters at all
        Assert.Equal("profile", id3);

        (d, var copy) = DeckEdits.AddProfile(d, "Meeting copy", copyFrom: "meeting");
        Assert.Equal(DeckEdits.Profile(d, "meeting").Tiles, DeckEdits.Profile(d, copy).Tiles);

        d = DeckEdits.RenameProfile(d, "meeting", "Calls");
        Assert.Equal("Calls", DeckEdits.Profile(d, "meeting").Name);
        Assert.Equal(2, d.AppProfiles!.Count(m => m.Profile == "meeting"));
    }

    [Fact]
    public void Deleting_a_profile_removes_its_rules_and_default_can_move()
    {
        var d = DeckEdits.SetDefault(Deck, "meeting");
        Assert.Equal("meeting", d.DefaultProfile);
        d = DeckEdits.DeleteProfile(d, "default");
        Assert.Equal(["meeting"], d.Profiles.Select(p => p.Id));

        d = DeckEdits.DeleteProfile(DeckEdits.AddProfile(Deck, "Spare").Deck, "spare");
        Assert.Equal(2, d.Profiles.Count);

        var withoutMeeting = DeckEdits.DeleteProfile(Deck, "meeting");
        Assert.Empty(withoutMeeting.AppProfiles!);
    }

    [Fact]
    public void Save_validates_writes_backs_up_and_goes_live()
    {
        DeckConfig? published = null;
        _service.Reloaded += c => published = c;
        var d = DeckEdits.SetTile(Deck, "default", 1, "Lock", "power.lock");

        var r = _service.Save(d);
        Assert.True(r.Ok);
        Assert.Same(r.Config, _service.Current);
        Assert.Same(r.Config, published);
        Assert.Contains("hand-written comment", File.ReadAllText(_service.BackupPath));

        var written = File.ReadAllText(_service.FilePath);
        Assert.DoesNotContain("null", written);                                 // exe-less / title-less rules omit the field
        Assert.Contains("\"title\": \"Meet - \"", written);
        var reloaded = _service.Reload();
        Assert.True(reloaded.Ok);
        Assert.Equal(DeckEdits.Serialize(d), DeckEdits.Serialize(reloaded.Config!));
    }

    [Fact]
    public void Save_refuses_an_invalid_layout_and_writes_nothing()
    {
        var before = File.ReadAllText(_service.FilePath);
        var d = DeckEdits.SetTile(Deck, "default", 1, "Gone", "app.deleted");
        d = DeckEdits.SetRules(d, [new AppProfileMapping("Zoom.exe", "meeting"), new AppProfileMapping("zoom.exe", "default")]);

        var r = _service.Save(d);
        Assert.False(r.Ok);
        Assert.Contains(r.Errors, e => e.Contains("app.deleted"));
        Assert.Contains(r.Errors, e => e.Contains("mapped twice"));
        Assert.Equal(before, File.ReadAllText(_service.FilePath));
        Assert.False(File.Exists(_service.BackupPath));
        Assert.Equal("mic.toggle", DeckEdits.Tile(_service.Current, "default", 0)!.Action);
    }

    [Theory]
    [InlineData("mixer.up", false)]
    [InlineData("debug.echo", false)]
    [InlineData("mic.toggle", true)]
    [InlineData("app.chrome", true)]
    public void Mixer_and_debug_actions_are_not_offered_for_tiles(string id, bool usable)
    {
        Assert.Equal(usable, DeckEdits.UsableOnTile(id));
    }
}

public sealed class TileChoiceTests : IDisposable
{
    private readonly string _dir = TempDir.Create();

    public void Dispose() => TempDir.Delete(_dir);

    [Fact]
    public void Choices_list_user_entries_first_then_built_ins_without_mixer_or_debug()
    {
        var store = new DeckHost.Core.Allowlist.AllowlistStore(Path.Combine(_dir, "allowlist.json"));
        var cmd = store.AddApp("Cmd", Path.Combine(Environment.SystemDirectory, "cmd.exe"));
        var mail = store.AddUrl("Mail", "https://mail.example.com/");
        using var h = new PluginHarness(new LauncherPlugin(store, new FakeLauncher()));
        h.Runtime.Registry.Add(new DebugPlugin());
        h.Runtime.Registry.Add(new MixerPlugin(() => new FakeMixer()));
        h.Runtime.Registry.Add(new PowerPlugin(new FakePower(true)));

        var choices = h.Runtime.Registry.TileChoices();
        Assert.Equal(cmd.Id, choices[0].Id);
        Assert.Equal("Apps", choices[0].Group);
        Assert.Equal((mail.Id, "Websites"), (choices[1].Id, choices[1].Group));
        Assert.Contains(choices, c => c.Id == "power.lock" && c.Group == "Power");
        Assert.DoesNotContain(choices, c => c.Id.StartsWith("mixer.", StringComparison.Ordinal) || c.Id.StartsWith("debug.", StringComparison.Ordinal));
    }
}
