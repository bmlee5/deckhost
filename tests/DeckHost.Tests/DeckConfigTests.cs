using DeckHost.Core.Config;
using DeckHost.Core.Plugins.BuiltIn;

namespace DeckHost.Tests;

/// <summary>M1: deck.json JSON Schema validation, unknown allowlist IDs, keep-last-good reload.</summary>
public sealed class DeckConfigTests
{
    private static readonly IReadOnlySet<string> Known = new HashSet<string> { "app.code", "url.mail", "debug.echo" };

    private const string Valid = """
        {
          "version": 1,
          "defaultProfile": "default",
          "profiles": [
            { "id": "default", "name": "Default", "tiles": [
              { "slot": 0, "label": "VS Code", "action": "app.code" },
              { "slot": 11, "label": "Mail", "action": "url.mail" }
            ] },
            { "id": "code", "name": "Coding", "tiles": [] }
          ],
          "appProfiles": [ { "exe": "Code.exe", "profile": "code" } ]
        }
        """;

    [Fact]
    public void Valid_config_loads()
    {
        var r = DeckConfigLoader.Load(Valid, Known);
        Assert.True(r.Ok, string.Join("\n", r.Errors));
        Assert.Equal(2, r.Config!.Profiles.Count);
        Assert.Equal("code", r.Config.AppProfiles![0].Profile);
    }

    [Fact]
    public void Unknown_action_id_is_rejected_with_a_clear_error()
    {
        var r = DeckConfigLoader.Load(Valid.Replace("url.mail", "app.not-allowlisted"), Known);
        Assert.False(r.Ok);
        Assert.Contains(r.Errors, e => e.Contains("app.not-allowlisted") && e.Contains("allowlist"));
    }

    [Theory]
    [InlineData("\"VS Code\"", "\"Thirteen-char\"")]         // label > 12
    [InlineData("\"slot\": 11", "\"slot\": 12")]               // slot out of range
    [InlineData("\"version\": 1", "\"version\": 2")]           // unknown version
    [InlineData("\"Code.exe\"", "\"C:\\\\Code.exe\"")]         // path instead of exe name
    [InlineData("\"action\": \"app.code\"", "\"action\": \"app.code\", \"path\": \"C:\\\\x.exe\"")] // no paths in deck.json
    public void Schema_violations_are_rejected(string from, string to)
    {
        var r = DeckConfigLoader.Load(Valid.Replace(from, to), Known);
        Assert.False(r.Ok);
        Assert.NotEmpty(r.Errors);
    }

    [Fact]
    public void Duplicate_slot_is_rejected()
    {
        var r = DeckConfigLoader.Load(Valid.Replace("\"slot\": 11", "\"slot\": 0"), Known);
        Assert.Contains(r.Errors, e => e.Contains("slot 0 is used twice"));
    }

    [Fact]
    public void Missing_default_profile_is_rejected()
    {
        var r = DeckConfigLoader.Load(Valid.Replace("\"defaultProfile\": \"default\"", "\"defaultProfile\": \"nope\""), Known);
        Assert.Contains(r.Errors, e => e.Contains("defaultProfile"));
    }

    [Fact]
    public void Mapping_to_unknown_profile_is_rejected()
    {
        var r = DeckConfigLoader.Load(Valid.Replace("\"profile\": \"code\"", "\"profile\": \"ghost\""), Known);
        Assert.Contains(r.Errors, e => e.Contains("ghost"));
    }

    [Fact]
    public void Malformed_json_reports_a_line()
    {
        var r = DeckConfigLoader.Load("{ \"version\": 1, ", Known);
        Assert.False(r.Ok);
        Assert.Contains("line", r.Errors[0]);
    }

    [Fact]
    public void Failed_reload_keeps_the_last_good_config()
    {
        var dir = TempDir.Create();
        try
        {
            var path = Path.Combine(dir, "deck.json");
            File.WriteAllText(path, Valid);
            var service = new DeckConfigService(path, () => Known);
            Assert.True(service.Reload().Ok);

            File.WriteAllText(path, Valid.Replace("app.code", "app.unknown"));
            Assert.False(service.Reload().Ok);
            Assert.Equal("app.code", service.Current.Profiles[0].Tiles[0].Action);
        }
        finally { TempDir.Delete(dir); }
    }

    [Fact]
    public void Default_file_is_created_and_valid()
    {
        var dir = TempDir.Create();
        try
        {
            var service = new DeckConfigService(Path.Combine(dir, "deck.json"), () => Known);
            Assert.True(service.Reload().Ok);
        }
        finally { TempDir.Delete(dir); }
    }

    [Fact]
    public void Every_built_in_action_id_can_be_used_on_a_tile()
    {
        var dir = TempDir.Create();
        try
        {
            var deckPath = Path.Combine(dir, "deck.json");
            File.WriteAllText(deckPath, """{ "version": 1, "defaultProfile": "default", "profiles": [ { "id": "default", "name": "Default", "tiles": [] } ] }""");
            var deck = new DeckConfigService(deckPath, () => new HashSet<string>());
            DeckHost.Core.Plugins.IDeckPlugin[] plugins =
            [
                new DeckHost.Core.Plugins.BuiltIn.DebugPlugin(),
                new DeckHost.Core.Plugins.BuiltIn.WeatherPlugin(new HttpClient(), () => WeatherLocation.Default),
                new DeckHost.Core.Plugins.BuiltIn.PomodoroPlugin(() => new PomodoroSettings(25, 5)),
                new DeckHost.Core.Plugins.BuiltIn.PowerPlugin(new FakePower(true)),
                new DeckHost.Core.Plugins.BuiltIn.MicPlugin(() => new FakeMic()),
                new DeckHost.Core.Plugins.BuiltIn.MixerPlugin(() => new FakeMixer()),
                new DeckHost.Core.Plugins.BuiltIn.MediaPlugin(() => Task.FromResult<DeckHost.Core.Platform.IMediaController>(new FakeMedia())),
                new DeckHost.Core.Plugins.BuiltIn.ProfilePlugin(deck, new FakeForegroundEvents(), new FakeProbe()),
            ];
            var ids = plugins.SelectMany(p => p.Actions).Select(a => a.Id).ToList();
            Assert.Contains("media.playPause", ids);
            Assert.Contains("power.displayOff", ids);

            foreach (var chunk in ids.Chunk(12))
            {
                var tiles = string.Join(",", chunk.Select((id, i) => $$"""{ "slot": {{i}}, "label": "T{{i}}", "action": "{{id}}" }"""));
                var json = $$"""{ "version": 1, "defaultProfile": "default", "profiles": [ { "id": "default", "name": "Default", "tiles": [ {{tiles}} ] } ] }""";
                var r = DeckConfigLoader.Load(json, ids.ToHashSet());
                Assert.True(r.Ok, string.Join("; ", r.Errors));
            }
            foreach (var p in plugins) p.Dispose();
        }
        finally { TempDir.Delete(dir); }
    }
}