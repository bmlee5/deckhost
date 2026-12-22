using System.Text.Json;
using DeckHost.Core.Allowlist;
using DeckHost.Core.Platform;
using DeckHost.Core.Plugins.BuiltIn;
using Xunit;

namespace DeckHost.Tests;

internal sealed class FakeIcons : IIconSource
{
    public Func<string, string?> Make { get; set; } = path => IconCache.Prefix + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("png:" + Path.GetFileName(path)));
    public int Calls;
    public string? PngDataUri(string exePath)
    {
        Interlocked.Increment(ref Calls);
        return Make(exePath);
    }
}

public sealed class IconCacheTests
{
    [Fact]
    public void Caches_per_path_and_rejects_anything_but_a_png_data_uri()
    {
        var src = new FakeIcons();
        var get = IconCache.Cached(src);
        var first = get(@"C:\Apps\a.exe");
        Assert.StartsWith(IconCache.Prefix, first);
        Assert.Equal(first, get(@"C:\Apps\a.exe"));
        Assert.Equal(1, src.Calls);

        src.Make = _ => "javascript:alert(1)";
        Assert.Null(get(@"C:\Apps\b.exe"));
        src.Make = _ => "data:image/svg+xml;base64,AAAA";
        Assert.Null(get(@"C:\Apps\c.exe"));
        src.Make = _ => throw new IOException("locked");
        Assert.Null(get(@"C:\Apps\d.exe"));
    }

    [Fact]
    public void No_source_means_no_icons()
    {
        Assert.Null(IconCache.Cached(null)(@"C:\Apps\a.exe"));
    }
}

public sealed class LauncherIconTests : IDisposable
{
    private readonly string _dir = TempDir.Create();

    public void Dispose() => TempDir.Delete(_dir);

    [Fact]
    public async Task Publishes_app_icons_by_action_id_and_follows_allowlist_edits()
    {
        var store = new AllowlistStore(Path.Combine(_dir, "allowlist.json"));
        var cmd = store.AddApp("Cmd", Path.Combine(Environment.SystemDirectory, "cmd.exe"));
        store.AddUrl("Mail", "https://mail.example.com/");
        var plugin = new LauncherPlugin(store, new FakeLauncher(), new FakeIcons());
        using var h = new PluginHarness(plugin);
        await plugin.IconsReady;

        var icons = h.State("appIcons");
        Assert.Equal([cmd.Id], icons.EnumerateObject().Select(p => p.Name));
        Assert.StartsWith(IconCache.Prefix, icons.GetProperty(cmd.Id).GetString());

        var notepad = store.AddApp("Notepad", Path.Combine(Environment.SystemDirectory, "notepad.exe"));
        await plugin.IconsReady;
        Assert.True(h.State("appIcons").TryGetProperty(notepad.Id, out _));
    }

    [Fact]
    public async Task Bad_icons_are_left_out()
    {
        var store = new AllowlistStore(Path.Combine(_dir, "allowlist.json"));
        store.AddApp("Cmd", Path.Combine(Environment.SystemDirectory, "cmd.exe"));
        var plugin = new LauncherPlugin(store, new FakeLauncher(), new FakeIcons { Make = _ => "https://evil.example/x.png" });
        using var h = new PluginHarness(plugin);
        await plugin.IconsReady;
        Assert.Empty(h.State("appIcons").EnumerateObject());
    }
}

internal sealed class PathMixer : IMixerController
{
    public List<MixerEntry> Entries { get; } =
    [
        new("master", "Master", 0.5f, false),
        new("chrome", "Google Chrome", 0.9f, false, @"C:\Apps\chrome.exe"),
    ];
    public IReadOnlyList<MixerEntry> Read() => Entries.ToArray();
    public bool SetVolume(string key, float volume) => true;
    public bool SetMute(string key, bool muted) => true;
    public void Dispose() { }
}

public sealed class MixerIconTests
{
    [Fact]
    public void Publishes_icons_once_per_new_app_and_never_sends_exe_paths()
    {
        var mixer = new PathMixer();
        var icons = new FakeIcons();
        var plugin = new MixerPlugin(() => mixer, icons: icons);
        using var h = new PluginHarness(plugin);

        var state = h.State("mixerIcons");
        Assert.Equal(["chrome"], state.EnumerateObject().Select(p => p.Name));
        Assert.DoesNotContain("chrome.exe", h.State("mixer").GetRawText(), StringComparison.OrdinalIgnoreCase);

        var seq = h.Runtime.Hub.Seq;
        h.Time.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(seq, h.Runtime.Hub.Seq);   // nothing new: no icon republish
        Assert.Equal(1, icons.Calls);

        mixer.Entries.Add(new MixerEntry("spotify", "Spotify", 0.3f, false, @"C:\Apps\spotify.exe"));
        h.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(h.State("mixerIcons").TryGetProperty("spotify", out _));
    }
}
