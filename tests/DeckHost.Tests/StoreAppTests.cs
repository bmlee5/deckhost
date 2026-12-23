using System.Text.Json;
using DeckHost.Core.Allowlist;
using DeckHost.Core.Platform;
using DeckHost.Core.Plugins;
using DeckHost.Core.Plugins.BuiltIn;
using Xunit;

namespace DeckHost.Tests;

public sealed class StoreAppTests : IDisposable
{
    private readonly string _dir = TempDir.Create();

    public void Dispose() => TempDir.Delete(_dir);

    [Theory]
    [InlineData("MSTeams_8wekyb3d8bbwe!MSTeams", "MSTeams_8wekyb3d8bbwe")]
    [InlineData("Microsoft.OutlookForWindows_8wekyb3d8bbwe!Microsoft.OutlookforWindows", "Microsoft.OutlookForWindows_8wekyb3d8bbwe")]
    [InlineData("Facebook.Muse_8xx8rvfyw5nnt!App", "Facebook.Muse_8xx8rvfyw5nnt")]
    public void Real_aumids_parse_to_their_package_family(string aumid, string pfn)
    {
        Assert.True(StoreApps.TryParseAumid(aumid, out var parsed));
        Assert.Equal(pfn, parsed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("MSTeams_8wekyb3d8bbwe")]                         // no app id
    [InlineData("MSTeams_8wekyb3d8bbwe!MSTeams --flag")]          // arguments
    [InlineData("MSTeams_8wekyb3d8bbwe!MS Teams")]
    [InlineData("MSTeams_8WEKYB3D8BBWE!MSTeams")]                 // publisher id is lowercase base32
    [InlineData("MSTeams_8wekyb3d8bb!MSTeams")]                   // publisher id is 13 chars
    [InlineData(@"..\..\x_8wekyb3d8bbwe!App")]
    [InlineData(@"C:\Windows\notepad.exe")]
    [InlineData("shell:AppsFolder\\MSTeams_8wekyb3d8bbwe!MSTeams")]
    public void Anything_else_is_not_an_aumid(string? aumid)
    {
        Assert.False(StoreApps.TryParseAumid(aumid, out _));
    }

    [Fact]
    public void Store_entries_with_a_mismatched_pin_are_dropped_on_load()
    {
        var path = Path.Combine(_dir, "allowlist.json");
        File.WriteAllText(path, """
            [
              { "id": "app.teams", "kind": "app", "label": "Teams", "target": "MSTeams_8wekyb3d8bbwe!MSTeams", "pin": "package", "pinValue": "MSTeams_8wekyb3d8bbwe" },
              { "id": "app.fake", "kind": "app", "label": "Fake", "target": "MSTeams_8wekyb3d8bbwe!MSTeams", "pin": "package", "pinValue": "Evil_aaaaaaaaaaaaa" },
              { "id": "app.path", "kind": "app", "label": "Path", "target": "MSTeams_8wekyb3d8bbwe!MSTeams", "pin": "none" }
            ]
            """);
        var store = new AllowlistStore(path);
        Assert.Equal(["app.teams"], store.List().Select(e => e.Id));
    }

    [Fact]
    public void Adding_a_store_app_that_is_not_installed_is_refused()
    {
        var store = new AllowlistStore(Path.Combine(_dir, "allowlist.json"));
        Assert.Throws<AllowlistValidationException>(() => store.AddStoreApp("Nope", "NotInstalled.Package_aaaaaaaaaaaaa!App"));
        Assert.Throws<AllowlistValidationException>(() => store.AddStoreApp("Bad", @"C:\Windows\notepad.exe"));
        Assert.Empty(store.List());
    }

    [Fact]
    public async Task Uninstalled_store_app_reports_missing_and_is_never_activated()
    {
        var path = Path.Combine(_dir, "allowlist.json");
        File.WriteAllText(path, """
            [ { "id": "app.gone", "kind": "app", "label": "Gone", "target": "Gone.App_aaaaaaaaaaaaa!App", "pin": "package", "pinValue": "Gone.App_aaaaaaaaaaaaa" } ]
            """);
        var launcher = new FakeLauncher();
        var plugin = new LauncherPlugin(new AllowlistStore(path), launcher);
        using var h = new PluginHarness(plugin);
        Assert.Equal(ResultCodes.Missing, (await plugin.ExecuteAsync("app.gone", null, CancellationToken.None)).Code);
        Assert.Empty(launcher.Calls);
    }

    [Fact]
    public async Task Installed_store_app_is_added_pinned_and_activated_by_aumid()
    {
        // Any Store app on this machine will do; Windows always ships some.
        var app = StoreApps.List().FirstOrDefault();
        if (app is null) return;

        var store = new AllowlistStore(Path.Combine(_dir, "allowlist.json"));
        var entry = store.AddInstalled("Store app", app);
        Assert.Equal(AllowlistKind.App, entry.Kind);
        Assert.Equal(PinMode.Package, entry.Pin);
        Assert.Equal(app.Aumid, entry.Target);
        Assert.StartsWith("app.", entry.Id);
        Assert.Equal(VerifyOutcome.Ok, BinaryPinning.Verify(entry));
        Assert.Equal(entry, store.Reapprove(entry.Id) with { ApprovedAt = entry.ApprovedAt });

        var launcher = new FakeLauncher();
        var plugin = new LauncherPlugin(store, launcher);
        using var h = new PluginHarness(plugin);
        Assert.True((await plugin.ExecuteAsync(entry.Id, null, CancellationToken.None)).Ok);
        Assert.Equal(["store:" + app.Aumid], launcher.Calls);

        launcher.Throw = new System.Runtime.InteropServices.COMException("refused");
        Assert.Equal(ResultCodes.Error, (await plugin.ExecuteAsync(entry.Id, null, CancellationToken.None)).Code);
    }

    [Fact]
    public void Icon_cache_asks_for_package_logos_by_aumid()
    {
        var src = new FakeIcons();
        var get = IconCache.Cached(src);
        Assert.Null(get("MSTeams_8wekyb3d8bbwe!MSTeams"));     // FakeIcons has no package logos
        Assert.Equal(0, src.Calls);                              // and the exe path route was not used
        Assert.NotNull(get(@"C:\Apps\a.exe"));
    }
}

public sealed class PickerSourcesTests : IDisposable
{
    private readonly string _start = TempDir.Create();
    private readonly string _taskbar = TempDir.Create();
    private readonly Dictionary<string, (string, string)?> _links = new(StringComparer.OrdinalIgnoreCase);

    private sealed class Reader(Dictionary<string, (string, string)?> links) : IShortcutReader
    {
        public (string Target, string Arguments)? Read(string lnkPath) =>
            links.TryGetValue(Path.GetFileName(lnkPath), out var v) ? v : throw new IOException("corrupt");
    }

    public void Dispose()
    {
        TempDir.Delete(_start);
        TempDir.Delete(_taskbar);
    }

    private void Link(string root, string name, (string, string)? target)
    {
        File.WriteAllText(Path.Combine(root, name + ".lnk"), "");
        _links[name + ".lnk"] = target;
    }

    private static bool Exists(string p) => !p.Contains("Missing", StringComparison.Ordinal);

    [Fact]
    public void Squirrel_update_links_map_to_the_stub_exe()
    {
        Assert.Equal(@"C:\U\Discord\Discord.exe",
            InstalledApps.SquirrelStub((@"C:\U\Discord\Update.exe", "--processStart Discord.exe"), Exists));
        Assert.Equal(@"C:\U\slack\slack.exe",
            InstalledApps.SquirrelStub((@"C:\U\slack\Update.exe", "--processStart \"slack.exe\""), Exists));
        Assert.Null(InstalledApps.SquirrelStub((@"C:\U\Missing\Update.exe", "--processStart App.exe"), Exists));
        Assert.Null(InstalledApps.SquirrelStub((@"C:\U\x\Update.exe", "--processStart App.exe --process-start-args x"), Exists));
        Assert.Null(InstalledApps.SquirrelStub((@"C:\U\x\Update.exe", @"--processStart ..\..\cmd.exe"), Exists));
        Assert.Null(InstalledApps.SquirrelStub((@"C:\U\x\Setup.exe", "--processStart App.exe"), Exists));
    }

    [Fact]
    public void Taskbar_pins_come_first_and_store_apps_are_merged()
    {
        Link(_start, "Word", (@"C:\Office\WINWORD.EXE", ""));
        Link(_start, "Chrome", (@"C:\Chrome\chrome.exe", ""));
        Link(_start, "Discord", (@"C:\U\Discord\Update.exe", "--processStart Discord.exe"));
        Link(_taskbar, "Google Chrome", (@"C:\Chrome\chrome.exe", ""));
        Link(_taskbar, "Microsoft Teams", null);                                  // Store pins have no path
        Link(_taskbar, "KakaoTalk", (@"C:\Kakao\KakaoTalk.exe", ""));             // pinned but not in Start

        InstalledApp[] store =
        [
            new("Microsoft Teams", "", Aumid: "MSTeams_8wekyb3d8bbwe!MSTeams"),
            new("Outlook", "", Aumid: "Microsoft.OutlookForWindows_8wekyb3d8bbwe!Microsoft.OutlookforWindows"),
        ];
        var all = InstalledApps.Collect([_start], _taskbar, new Reader(_links), store, Exists);

        Assert.Equal(["Chrome", "KakaoTalk", "Microsoft Teams", "Discord", "Outlook", "Word"], all.Select(a => a.Name));
        Assert.Equal([true, true, true, false, false, false], all.Select(a => a.Pinned));
        Assert.Equal(@"C:\U\Discord\Discord.exe", all.Single(a => a.Name == "Discord").Target);
        Assert.Equal("MSTeams_8wekyb3d8bbwe!MSTeams", all.Single(a => a.Name == "Microsoft Teams").Target);
    }
}
