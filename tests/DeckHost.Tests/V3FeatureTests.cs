using System.Net;
using System.Text;
using System.Text.Json;
using DeckHost.Core.Allowlist;
using DeckHost.Core.Config;
using DeckHost.Core.Input;
using DeckHost.Core.Platform;
using DeckHost.Core.Plugins;
using DeckHost.Core.Plugins.BuiltIn;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace DeckHost.Tests;

public sealed class V3FeatureTests : IDisposable
{
    private readonly string _dir = TempDir.Create();

    public void Dispose() => TempDir.Delete(_dir);

    private static Task<ActionResult> ExecAsync(PluginHarness h, string actionId, object? args = null)
    {
        JsonElement? el = args is null ? null : JsonSerializer.SerializeToElement(args);
        return h.Runtime.Registry.Find(actionId)!.Plugin.ExecuteAsync(actionId, el, CancellationToken.None);
    }

    [Fact]
    public async Task Pomodoro_refresh_settings_updates_idle_duration_and_rolls_day_at_midnight()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 22, 23, 59, 0, TimeSpan.Zero));
        var settings = new PomodoroSettings(25, 5);
        var pomo = new PomodoroPlugin(() => settings);
        using var h = new PluginHarness(pomo, time);

        settings = new PomodoroSettings(40, 10);
        pomo.RefreshSettings();
        var state = h.State("pomodoro");
        Assert.Equal(40, state.GetProperty("workMin").GetInt32());
        Assert.Equal(40 * 60_000, state.GetProperty("remainingMs").GetInt64());

        Assert.True((await ExecAsync(h, "pomodoro.toggle")).Ok);
        Assert.True((await ExecAsync(h, "pomodoro.skip")).Ok);
        Assert.Equal(1, h.State("pomodoro").GetProperty("completedToday").GetInt32());

        time.Advance(TimeSpan.FromHours(24));
        Assert.Equal(0, h.State("pomodoro").GetProperty("completedToday").GetInt32());
    }

    [Fact]
    public void Allowlist_edit_methods_preserve_action_id()
    {
        var store = new AllowlistStore(Path.Combine(_dir, "allowlist.json"));
        var url = store.AddUrl("Docs", "https://example.com/v1");
        var hk = store.AddHotkey("Mute", "Ctrl+Shift+M");
        var macro = store.AddMacro("Morning", [new MacroStep(url.Id, 100)]);

        Assert.Equal(url.Id, store.UpdateUrl(url.Id, "Docs 2", "https://example.com/v2").Id);
        Assert.Equal("https://example.com/v2", store.Get(url.Id)!.Target);
        Assert.Equal("Docs 2", store.Get(url.Id)!.Label);

        Assert.Equal(hk.Id, store.UpdateHotkey(hk.Id, "Toggle", "Ctrl+Alt+M").Id);
        Assert.Equal("Ctrl+Alt+M", store.Get(hk.Id)!.Target);

        Assert.Equal(macro.Id, store.UpdateMacro(macro.Id, "Work", [new MacroStep(url.Id), new MacroStep(hk.Id, 200)]).Id);
        Assert.Equal(2, store.Get(macro.Id)!.Steps!.Count);

        Assert.Throws<AllowlistValidationException>(() => store.AddMacro("Bad", [new MacroStep("power.lock")]));
        Assert.Throws<AllowlistValidationException>(() => store.AddMacro("Recur", [new MacroStep("macro.work")]));
    }

    [Fact]
    public void Deck_schema_supports_tile_icon_color_and_folder_target()
    {
        var known = new HashSet<string> { "profile.open", "power.lock", "window.snapLeft" };
        const string json = """
            {
              "version": 1,
              "defaultProfile": "default",
              "profiles": [
                { "id": "default", "name": "Default", "tiles": [
                  { "slot": 0, "label": "Dev", "action": "profile.open", "icon": "folderOpen", "color": "purple", "target": "dev" }
                ] },
                { "id": "dev", "name": "Dev", "tiles": [
                  { "slot": 0, "label": "Left", "action": "window.snapLeft" }
                ] }
              ]
            }
            """;
        var ok = DeckConfigLoader.Load(json, known);
        Assert.True(ok.Ok, string.Join("\n", ok.Errors));
        Assert.Equal("dev", ok.Config!.Profiles[0].Tiles[0].Target);

        var bad = DeckConfigLoader.Load(json.Replace("\"target\": \"dev\"", "\"target\": \"ghost\""), known);
        Assert.False(bad.Ok);
        Assert.Contains(bad.Errors, e => e.Contains("ghost"));
    }

    [Fact]
    public void EnsureToolsProfile_creates_non_duplicate_tools_profile()
    {
        var known = new HashSet<string> { "pomodoro.toggle", "clipboard.clear", "desktop.prev", "desktop.next", "desktop.new", "power.lock" };
        var deck = DeckEdits.EnsureToolsProfile(DeckConfig.Empty, known);
        var tools = deck.Profiles.Single(p => p.Id == "tools");
        Assert.Equal(6, tools.Tiles.Count);
        Assert.Contains(tools.Tiles, t => t.Action == "desktop.prev");
        Assert.DoesNotContain(tools.Tiles, t => t.Action is "media.playPause" or "mic.toggle" or "weather.refresh");
    }

    [Fact]
    public async Task Profile_select_open_and_back_manage_navigation_stack()
    {
        var path = Path.Combine(_dir, "deck.json");
        File.WriteAllText(path, """
            {
              "version": 1,
              "defaultProfile": "default",
              "profiles": [
                { "id": "default", "name": "Default", "tiles": [] },
                { "id": "ai", "name": "AI", "tiles": [] },
                { "id": "dev", "name": "Dev", "tiles": [] }
              ]
            }
            """);
        var deck = new DeckConfigService(path, () => new HashSet<string>());
        Assert.True(deck.Reload().Ok);
        var events = new FakeForegroundEvents();
        var probe = new FakeProbe { Info = new ForegroundInfo(1, 100, "explorer.exe", false) };
        var plugin = new ProfilePlugin(deck, events, probe);
        using var h = new PluginHarness(plugin);

        Assert.True((await ExecAsync(h, "profile.open", new { profile = "ai" })).Ok);
        Assert.Equal("ai", h.State("profile").GetProperty("active").GetString());
        Assert.True(h.State("profile").GetProperty("canBack").GetBoolean());

        Assert.True((await ExecAsync(h, "profile.select", new { profile = "dev" })).Ok);
        Assert.Equal("dev", h.State("profile").GetProperty("active").GetString());

        Assert.True((await ExecAsync(h, "profile.back")).Ok);
        Assert.Equal("ai", h.State("profile").GetProperty("active").GetString());

        Assert.True((await ExecAsync(h, "profile.back")).Ok);
        Assert.Equal("default", h.State("profile").GetProperty("active").GetString());
        Assert.False(h.State("profile").GetProperty("canBack").GetBoolean());

        Assert.Equal(ResultCodes.BadArgs, (await ExecAsync(h, "profile.open")).Code);
        Assert.Equal(ResultCodes.Missing, (await ExecAsync(h, "profile.open", new { profile = "nope" })).Code);
    }

    [Fact]
    public async Task Launcher_focuses_running_app_unless_mode_is_new()
    {
        var store = new AllowlistStore(Path.Combine(_dir, "allowlist.json"));
        var cmd = store.AddApp("Cmd", Path.Combine(Environment.SystemDirectory, "cmd.exe"));
        var launcher = new FakeLauncher();
        var focuser = new FakeFocuser { FocusResult = true };
        using var h = new PluginHarness(new LauncherPlugin(store, launcher, focuser: focuser));

        var r1 = await ExecAsync(h, cmd.Id);
        Assert.True(r1.Ok);
        Assert.Equal(1, focuser.Calls);
        Assert.Empty(launcher.Calls);

        var r2 = await ExecAsync(h, cmd.Id, new { mode = "new" });
        Assert.True(r2.Ok);
        Assert.Equal(1, focuser.Calls);
        Assert.Single(launcher.Calls);
    }

    [Fact]
    public async Task Macro_plugin_runs_steps_in_order()
    {
        var store = new AllowlistStore(Path.Combine(_dir, "allowlist.json"));
        var macro = store.AddMacro("Combo", [new MacroStep("test.count"), new MacroStep("test.count", 50)]);
        var time = new FakeTimeProvider();
        using var runtime = new DeckRuntime(new DeckRuntimeOptions { Time = time });
        var counter = new TestPlugin();
        runtime.Registry.Add(counter);
        runtime.Registry.Add(new MacroPlugin(store, runtime.Registry, runtime.Lock));

        var msgs = new List<object>();
        var task = runtime.Dispatcher.Dispatch("dev1",
            new ActionRequest("a1", macro.Id, time.GetUtcNow().ToUnixTimeMilliseconds(), null, null), msgs.Add);
        for (var i = 0; i < 15 && !task.IsCompleted; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(20));
            await Task.Delay(5);
        }
        await task;
        Assert.Equal(2, counter.Count);
    }

    [Fact]
    public async Task Clipboard_plugin_publishes_metadata_only_and_clears()
    {
        var clip = new FakeClipboard { Text = "secret-password-value" };
        using var h = new PluginHarness(new ClipboardPlugin(clip));
        var state = h.State("clipboard");
        Assert.Equal("text", state.GetProperty("kind").GetString());
        Assert.Equal("secret-password-value".Length, state.GetProperty("chars").GetInt32());
        Assert.DoesNotContain("secret", state.GetRawText());

        Assert.True((await ExecAsync(h, "clipboard.clear")).Ok);
        Assert.Null(clip.Text);
        Assert.Equal("empty", h.State("clipboard").GetProperty("kind").GetString());
    }

    [Fact]
    public async Task Window_snap_plugin_sends_guarded_chords()
    {
        var probe = new FakeProbe { Info = new ForegroundInfo(42, 100, "notepad.exe", false) };
        var kb = new FakeKeyboard();
        var guard = new InjectionGuard(probe, kb);
        var time = new FakeTimeProvider();
        using var runtime = new DeckRuntime(new DeckRuntimeOptions { Time = time, InjectionGuard = guard });
        runtime.Registry.Add(new WindowSnapPlugin());

        var sent = new List<object>();
        foreach (var id in new[] { "window.snapLeft", "desktop.prev", "desktop.next", "desktop.new" })
        {
            await runtime.Dispatcher.Dispatch("dev1",
                new ActionRequest("s-" + id, id, time.GetUtcNow().ToUnixTimeMilliseconds(), null, null), sent.Add);
        }
        Assert.Equal(4, kb.Sent.Count);
    }

    [Fact]
    public void Ai_usage_plugin_dedupes_messages_and_triggers_alert()
    {
        var projDir = Path.Combine(_dir, "projects", "test");
        Directory.CreateDirectory(projDir);
        var alertFile = Path.Combine(_dir, "agent-alert.json");
        var now = new DateTimeOffset(2026, 12, 22, 18, 0, 0, TimeSpan.Zero);
        var time = new FakeTimeProvider(now);
        var jsonl = Path.Combine(projDir, "session.jsonl");
        var lines = new[]
        {
            JsonSerializer.Serialize(new
            {
                type = "assistant",
                timestamp = now.AddMinutes(-10).ToString("O"),
                message = new { id = "m1", model = "claude-opus-5-6", usage = new { input_tokens = 100, cache_read_input_tokens = 900, cache_creation_input_tokens = 0, output_tokens = 50 } }
            }),
            JsonSerializer.Serialize(new
            {
                type = "assistant",
                timestamp = now.AddMinutes(-9).ToString("O"),
                message = new { id = "m1", model = "claude-opus-5-6", usage = new { input_tokens = 100, cache_read_input_tokens = 900, cache_creation_input_tokens = 0, output_tokens = 200 } }
            }),
            JsonSerializer.Serialize(new
            {
                type = "assistant",
                timestamp = now.AddHours(-6).ToString("O"),
                message = new { id = "m2", model = "claude-opus-5-6", usage = new { input_tokens = 50, cache_read_input_tokens = 0, cache_creation_input_tokens = 0, output_tokens = 50 } }
            }),
        };
        File.WriteAllLines(jsonl, lines);
        File.SetLastWriteTimeUtc(jsonl, now.UtcDateTime.AddMinutes(-2));

        var plugin = new AiUsagePlugin(
            Path.Combine(_dir, "projects"),
            alertFile,
            claudeLimitsFile: Path.Combine(_dir, "no-limits.json"));
        using var h = new PluginHarness(plugin, time);

        var ai = h.State("ai");
        Assert.True(ai.GetProperty("available").GetBoolean());
        Assert.Equal(1200, ai.GetProperty("window5hTokens").GetInt64());
        Assert.Equal(90, ai.GetProperty("cacheHitPct").GetInt32());
        Assert.Equal("Opus 5.6", ai.GetProperty("model").GetString());
        Assert.Equal(0, ai.GetProperty("alertSeq").GetInt32());

        File.WriteAllText(alertFile, """{ "title": "Build passed", "kind": "done" }""");
        File.SetLastWriteTimeUtc(alertFile, now.UtcDateTime.AddSeconds(5));
        plugin.Scan();
        ai = h.State("ai");
        Assert.Equal(1, ai.GetProperty("alertSeq").GetInt32());
        Assert.Equal("Build passed", ai.GetProperty("alertText").GetString());
        Assert.Equal("done", ai.GetProperty("alertKind").GetString());
        Assert.Equal(300, ai.GetProperty("fresh5hTokens").GetInt64()); // input 100 + output 200 (cache read excluded)
    }

    [Fact]
    public async Task Ai_usage_plugin_parses_claude_limits_fable_and_agy_json()
    {
        var limitsFile = Path.Combine(_dir, "claude-limits.json");
        var now = new DateTimeOffset(2026, 12, 22, 18, 0, 0, TimeSpan.Zero);
        var time = new FakeTimeProvider(now);
        var reset5h = now.AddHours(2).ToUnixTimeSeconds();
        var reset7d = now.AddDays(3).ToUnixTimeSeconds();

        File.WriteAllText(limitsFile, $$"""
            {
              "updatedAt": {{now.ToUnixTimeMilliseconds()}},
              "plan": "Max 5x",
              "model": { "display_name": "Opus 5.6" },
              "context_window": { "context_window_size": 200000, "used_percentage": 21 },
              "rate_limits": {
                "five_hour": { "used_percentage": 34, "resets_at": {{reset5h}} },
                "seven_day": { "used_percentage": 52, "resets_at": {{reset7d}} },
                "seven_day_fable": { "used_percentage": 9, "resets_at": {{reset7d}} }
              }
            }
            """);
        File.SetLastWriteTimeUtc(limitsFile, now.UtcDateTime);

        var agyJson = $$"""
            {
              "command": {
                "data": {
                  "plan": "AI Pro",
                  "credits": 1250,
                  "groups": [
                    { "name": "Gemini", "buckets": [
                      { "id": "5h", "remaining_fraction": 0.88, "reset_time": "{{now.AddHours(4):O}}" },
                      { "id": "weekly", "remaining_fraction": 0.73, "reset_time": "{{now.AddDays(5):O}}" }
                    ]},
                    { "name": "Claude / GPT", "buckets": [
                      { "id": "5h", "remaining_fraction": 0.92, "reset_time": "{{now.AddHours(4):O}}" }
                    ]}
                  ]
                }
              }
            }
            """;

        var agy = new FakeAgyRunner { Available = true, Output = agyJson };
        var plugin = new AiUsagePlugin(
            Path.Combine(_dir, "empty-projects"),
            Path.Combine(_dir, "alert.json"),
            claudeLimitsFile: limitsFile,
            agy: agy);
        using var h = new PluginHarness(plugin, time);
        await plugin.PollGeminiAsync(force: true);

        var ai = h.State("ai");
        var claude = ai.GetProperty("claude");
        Assert.Equal("Max 5x", claude.GetProperty("plan").GetString());
        Assert.True(claude.GetProperty("hasLimits").GetBoolean());
        Assert.Equal(3, claude.GetProperty("buckets").GetArrayLength());
        Assert.Equal("Weekly \u00B7 Fable", claude.GetProperty("buckets")[2].GetProperty("label").GetString());
        Assert.Equal(42000, claude.GetProperty("session").GetProperty("contextUsed").GetInt64());

        var gemini = ai.GetProperty("gemini");
        Assert.Equal("ok", gemini.GetProperty("status").GetString());
        Assert.Equal("AI Pro", gemini.GetProperty("plan").GetString());
        Assert.Equal(1250, gemini.GetProperty("credits").GetDouble());
        Assert.Equal(3, gemini.GetProperty("buckets").GetArrayLength());
        Assert.Equal(12, gemini.GetProperty("buckets")[0].GetProperty("usedPct").GetDouble());

        // Missing agy fallback
        var missing = new AiUsagePlugin(
            Path.Combine(_dir, "empty-projects"),
            Path.Combine(_dir, "alert.json"),
            claudeLimitsFile: Path.Combine(_dir, "missing.json"),
            agy: new FakeAgyRunner { Available = false });
        using var h2 = new PluginHarness(missing, time);
        Assert.Equal("not_installed", h2.State("ai").GetProperty("gemini").GetProperty("status").GetString());
    }

    [Fact]
    public void Nvidia_smi_csv_and_ping_ring_parse_correctly()
    {
        var g = NvidiaSmiProbe.ParseCsv("NVIDIA GeForce RTX 5070, 48, 16.06, 2048, 12288, 11");
        Assert.NotNull(g);
        Assert.Equal("NVIDIA GeForce RTX 5070", g!.Name);
        Assert.Equal(48, g.TempC);
        Assert.Equal(16.06, g.PowerW);
        Assert.Equal(2.0, g.VramUsedGb);
        Assert.Equal(12.0, g.VramTotalGb);
        Assert.Equal(11, g.UtilPct);

        var na = NvidiaSmiProbe.ParseCsv("RTX 5070, 50, [N/A], 1024, 12288, 0");
        Assert.NotNull(na);
        Assert.Null(na!.PowerW);

        var ring = new PingRing(4);
        Assert.Equal(new PingSample(12, 0), ring.Record(true, 12));
        Assert.Equal(new PingSample(null, 50), ring.Record(false, 0));
        Assert.Equal(new PingSample(14, 33), ring.Record(true, 14));
        Assert.Equal(new PingSample(16, 25), ring.Record(true, 16));
    }

    [Fact]
    public async Task System_plugin_publishes_enriched_hardware_fields()
    {
        var sampler = new FakeSysSampler();
        var plugin = new SystemPlugin(
            () => sampler,
            gpuProbe: new FakeGpuProbe(),
            pingProbe: new FakePingProbe(),
            readDrives: () => [new("C:", 32, 320, 1000), new("E:", 85, 850, 1000)],
            readHardware: () => new("Intel Core Ultra 7 270K Plus", 24),
            readUptimeSec: () => 277200);
        using var h = new PluginHarness(plugin);
        await Task.Delay(100); // allow async fake probes to populate
        plugin.Tick();

        var s = h.State("system");
        Assert.Equal("Intel Core Ultra 7 270K Plus", s.GetProperty("cpuName").GetString());
        Assert.Equal(24, s.GetProperty("cpuThreads").GetInt32());
        Assert.Equal(3.8, s.GetProperty("cpuGhz").GetDouble());
        Assert.Equal(1.2, s.GetProperty("swapUsedGb").GetDouble());
        Assert.Equal(8.0, s.GetProperty("swapTotalGb").GetDouble());
        Assert.Equal("NVIDIA GeForce RTX 5070", s.GetProperty("gpuName").GetString());
        Assert.Equal(48, s.GetProperty("gpuTempC").GetDouble());
        Assert.Equal(16, s.GetProperty("gpuPowerW").GetDouble());
        Assert.Equal(12.0, s.GetProperty("vramTotalGb").GetDouble());
        Assert.Equal(277200, s.GetProperty("uptimeSec").GetInt64());
        Assert.Equal(15, s.GetProperty("pingMs").GetInt32());
        Assert.Equal(0, s.GetProperty("pingLossPct").GetInt32());
        Assert.Equal(2, s.GetProperty("drives").GetArrayLength());
    }

    private sealed class FakeSysSampler : ISystemSampler
    {
        public SystemSample? Sample() => new(37, 57, 18.2, 32.0, 4, 5242880, 77824, 6, 1.9, 3.8, 1.2, 8.0);
        public void Dispose() { }
    }

    private sealed class FakeGpuProbe : INvidiaSmiProbe
    {
        public bool IsAvailable => true;
        public Task<GpuExtraSample?> SampleAsync(CancellationToken ct) =>
            Task.FromResult<GpuExtraSample?>(new("NVIDIA GeForce RTX 5070", 48, 16, 1.9, 12.0, 6));
    }

    private sealed class FakePingProbe : INetworkPingProbe
    {
        public Task<PingSample> ProbeAsync(CancellationToken ct) => Task.FromResult(new PingSample(15, 0));
    }

    private sealed class FakeAgyRunner : IAgyQuotaRunner
    {
        public bool Available { get; set; }
        public string? Output { get; set; }
        public bool IsAvailable => Available;
        public Task<string?> RunUsageJsonAsync(CancellationToken ct) => Task.FromResult(Output);
    }

    private sealed class FakeClaudeOAuth : IClaudeOAuthUsageClient
    {
        public bool Available { get; set; } = true;
        public int Calls { get; private set; }
        public Func<DateTimeOffset, ClaudeOAuthFetchResult> Respond { get; set; } = _ => new(ClaudeOAuthOutcome.Unavailable);
        public bool IsAvailable => Available;
        public Task<ClaudeOAuthFetchResult> FetchUsageJsonAsync(DateTimeOffset now, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(Respond(now));
        }
    }

    [Fact]
    public void Claude_oauth_parser_handles_limits_array_fallback_and_plan_names()
    {
        Assert.Equal("Max 5x", ClaudeOAuthUsageClient.FormatClaudePlan("default_claude_max_5x", "max"));
        Assert.Equal("Max 20x", ClaudeOAuthUsageClient.FormatClaudePlan("default_claude_max_20x", "max"));
        Assert.Equal("Max", ClaudeOAuthUsageClient.FormatClaudePlan(null, "max"));
        Assert.Equal("Pro", ClaudeOAuthUsageClient.FormatClaudePlan(null, "pro"));

        const string limitsJson = """
            {
              "five_hour": { "utilization": 2.0, "utilization_precise": 1.8, "resets_at": "2026-12-23T21:10:00+00:00" },
              "seven_day": { "utilization": 0.0, "utilization_precise": 0.0, "resets_at": "2026-12-30T11:00:00+00:00" },
              "limits": [
                { "kind": "session", "group": "session", "percent": 2, "percent_precise": 1.8, "resets_at": "2026-12-23T21:10:00+00:00" },
                { "kind": "weekly_all", "group": "weekly", "percent": 11, "percent_precise": 11.2, "resets_at": "2026-12-30T11:00:00+00:00" },
                { "kind": "weekly_scoped", "group": "weekly", "percent": 24, "percent_precise": 24.4, "resets_at": "2026-12-30T11:00:00+00:00", "scope": { "model": { "display_name": "Fable" }, "surface": null }, "scope_key": "fable" }
              ]
            }
            """;

        var parsed = AiUsagePlugin.ParseClaudeOAuthUsageJson(limitsJson, "Max 5x", 1_798_045_000_000);
        Assert.NotNull(parsed);
        Assert.Equal("Max 5x", parsed!.Plan);
        Assert.Equal(3, parsed.Buckets.Count);
        Assert.Equal("5-hour session", parsed.Buckets[0].Label);
        Assert.Equal(1.8, parsed.Buckets[0].UsedPct);
        Assert.Equal("Weekly", parsed.Buckets[1].Label);
        Assert.Equal(11.2, parsed.Buckets[1].UsedPct);
        Assert.Equal("seven_day_fable", parsed.Buckets[2].Id);
        Assert.Equal("Weekly \u00B7 Fable", parsed.Buckets[2].Label);
        Assert.Equal(24.4, parsed.Buckets[2].UsedPct);
        Assert.Equal(DateTimeOffset.Parse("2026-12-30T11:00:00+00:00").ToUnixTimeMilliseconds(), parsed.Buckets[2].ResetsAtMs);

        // Fallback when limits array is absent; ignores breakdown/oauth_apps/nulls.
        const string fallbackJson = """
            {
              "five_hour": { "utilization_precise": 14.3, "resets_at": "2026-12-23T21:10:00+00:00" },
              "seven_day": { "utilization": 7.0, "resets_at": "2026-12-30T11:00:00+00:00" },
              "seven_day_fable": { "utilization": 33.5, "resets_at": "2026-12-30T11:00:00+00:00" },
              "seven_day_opus": null,
              "seven_day_oauth_apps": { "utilization": 99.0 },
              "seven_day_breakdown": { "opus": 7.0 }
            }
            """;

        var fb = AiUsagePlugin.ParseClaudeOAuthUsageJson(fallbackJson, "Max", 1_798_045_000_000);
        Assert.NotNull(fb);
        Assert.Equal(3, fb!.Buckets.Count);
        Assert.Equal(14.3, fb.Buckets[0].UsedPct);
        Assert.Equal("Weekly \u00B7 Fable", fb.Buckets[2].Label);
        Assert.Equal(33.5, fb.Buckets[2].UsedPct);
    }

    [Fact]
    public async Task Claude_oauth_merges_statusline_triggers_on_vscode_jsonl_and_backs_off_on_429()
    {
        var projDir = Path.Combine(_dir, "projects", "vscode");
        Directory.CreateDirectory(projDir);
        var limitsFile = Path.Combine(_dir, "claude-limits.json");
        var now = new DateTimeOffset(2026, 12, 23, 17, 0, 0, TimeSpan.Zero);
        var time = new FakeTimeProvider(now);

        var oauthJson = """
            {
              "limits": [
                { "kind": "session", "group": "session", "percent_precise": 2.0, "resets_at": "2026-12-23T21:10:00+00:00" },
                { "kind": "weekly_all", "group": "weekly", "percent_precise": 10.0, "resets_at": "2026-12-30T11:00:00+00:00" },
                { "kind": "weekly_scoped", "group": "weekly", "percent_precise": 18.0, "resets_at": "2026-12-30T11:00:00+00:00", "scope": { "model": { "display_name": "Fable" } }, "scope_key": "fable" }
              ]
            }
            """;

        var oauth = new FakeClaudeOAuth
        {
            Respond = _ => new(ClaudeOAuthOutcome.Ok, Body: oauthJson, Plan: "Max 5x")
        };

        var plugin = new AiUsagePlugin(
            Path.Combine(_dir, "projects"),
            Path.Combine(_dir, "alert.json"),
            interval: TimeSpan.FromHours(1),
            claudeLimitsFile: limitsFile,
            claudeOAuth: oauth);
        using var h = new PluginHarness(plugin, time);

        await Eventually.TrueAsync(() => oauth.Calls == 1);
        var claude = h.State("ai").GetProperty("claude");
        Assert.Equal("Max 5x", claude.GetProperty("plan").GetString());
        Assert.Equal(3, claude.GetProperty("buckets").GetArrayLength());

        // Newer statusLine updates 5h/7d while preserving Weekly · Fable from OAuth.
        var newerMs = now.AddSeconds(10).ToUnixTimeMilliseconds();
        File.WriteAllText(limitsFile, $$"""
            {
              "updatedAt": {{newerMs}},
              "model": "Opus 5.6",
              "rate_limits": {
                "five_hour": { "used_percentage": 9, "resets_at": {{now.AddHours(3).ToUnixTimeSeconds()}} },
                "seven_day": { "used_percentage": 12, "resets_at": {{now.AddDays(5).ToUnixTimeSeconds()}} }
              }
            }
            """);
        File.SetLastWriteTimeUtc(limitsFile, now.UtcDateTime.AddSeconds(10));
        plugin.Scan();

        var buckets = h.State("ai").GetProperty("claude").GetProperty("buckets");
        Assert.Equal(3, buckets.GetArrayLength());
        Assert.Equal(9, buckets[0].GetProperty("usedPct").GetDouble());
        Assert.Equal(12, buckets[1].GetProperty("usedPct").GetDouble());
        Assert.Equal("Weekly \u00B7 Fable", buckets[2].GetProperty("label").GetString());
        Assert.Equal(18, buckets[2].GetProperty("usedPct").GetDouble());

        // New VS Code jsonl entry inside 45s activity gap does NOT call OAuth yet.
        var jsonl = Path.Combine(projDir, "vs.jsonl");
        var line1 = JsonSerializer.Serialize(new
        {
            type = "assistant",
            timestamp = now.AddSeconds(20).ToString("O"),
            message = new { id = "vs1", model = "claude-opus-5-6", usage = new { input_tokens = 10, cache_read_input_tokens = 0, cache_creation_input_tokens = 0, output_tokens = 20 } }
        });
        File.WriteAllText(jsonl, line1 + "\n");
        File.SetLastWriteTimeUtc(jsonl, now.UtcDateTime.AddSeconds(20));
        time.Advance(TimeSpan.FromSeconds(20));
        plugin.Scan();
        await Task.Delay(50);
        Assert.Equal(1, oauth.Calls);

        // Past 45s activity gap, another new jsonl entry triggers OAuth refresh.
        var line2 = JsonSerializer.Serialize(new
        {
            type = "assistant",
            timestamp = now.AddSeconds(60).ToString("O"),
            message = new { id = "vs2", model = "claude-opus-5-6", usage = new { input_tokens = 10, cache_read_input_tokens = 0, cache_creation_input_tokens = 0, output_tokens = 25 } }
        });
        File.WriteAllText(jsonl, line1 + "\n" + line2 + "\n");
        File.SetLastWriteTimeUtc(jsonl, now.UtcDateTime.AddSeconds(60));
        oauth.Respond = _ => new(ClaudeOAuthOutcome.RateLimited, RetryAfter: TimeSpan.FromMinutes(6));
        time.Advance(TimeSpan.FromSeconds(40));
        plugin.Scan();
        await Eventually.TrueAsync(() => oauth.Calls == 2);
        await Task.Delay(50);

        // Existing buckets remain intact after 429, and force refresh respects backoff.
        Assert.Equal(3, h.State("ai").GetProperty("claude").GetProperty("buckets").GetArrayLength());
        time.Advance(TimeSpan.FromMinutes(2));
        await plugin.PollClaudeOAuthAsync(force: true);
        Assert.Equal(2, oauth.Calls);

        // Once backoff expires, polling resumes.
        time.Advance(TimeSpan.FromMinutes(5));
        oauth.Respond = _ => new(ClaudeOAuthOutcome.Ok, Body: oauthJson, Plan: "Max 5x");
        await plugin.PollClaudeOAuthAsync(force: false);
        Assert.Equal(3, oauth.Calls);
    }

    [Fact]
    public async Task Market_plugin_parses_quotes_and_falls_back_to_stale()
    {
        var fail = false;
        using var http = new HttpClient(new StubHandler(_ =>
        {
            if (fail) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            const string body = """{"chart":{"result":[{"meta":{"regularMarketPrice":505.0,"chartPreviousClose":500.0}}]}}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }));

        var plugin = new MarketPlugin(http, () => new MarketSettings(true, ["SPY", "bad sym!"]));
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var h = new PluginHarness(plugin, time);
        await plugin.RefreshAsync(force: true);

        var mk = h.State("market");
        Assert.True(mk.GetProperty("enabled").GetBoolean());
        Assert.False(mk.GetProperty("stale").GetBoolean());
        var q = mk.GetProperty("quotes")[0];
        Assert.Equal("SPY", q.GetProperty("symbol").GetString());
        Assert.Equal(1.0, q.GetProperty("changePct").GetDouble());

        fail = true;
        time.Advance(TimeSpan.FromMinutes(6));
        await plugin.RefreshAsync(force: false);
        mk = h.State("market");
        Assert.True(mk.GetProperty("stale").GetBoolean());
        Assert.Equal(1, mk.GetProperty("quotes").GetArrayLength());
    }

    [Fact]
    public async Task Market_plugin_uses_1d_range_regularMarketChangePercent_parallel_order_and_5s_cooldown()
    {
        var requests = 0;
        var inflight = 0;
        var maxInflight = 0;
        var round = 1;
        var urls = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var bothArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var http = new HttpClient(new AsyncStubHandler(async (req, ct) =>
        {
            var url = req.RequestUri!.ToString();
            urls.Enqueue(url);
            Interlocked.Increment(ref requests);
            var cur = Interlocked.Increment(ref inflight);
            int prevMax;
            while (cur > (prevMax = Volatile.Read(ref maxInflight)) && Interlocked.CompareExchange(ref maxInflight, cur, prevMax) != prevMax) { }
            if (cur >= 2) bothArrived.TrySetResult();

            try
            {
                if (round == 1)
                {
                    await bothArrived.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
                }
                var isSpy = url.Contains("/SPY?", StringComparison.Ordinal);
                var price = isSpy ? (round == 1 ? 500.0 : 510.0) : 200.0;
                var pct = isSpy ? (round == 1 ? 0.42 : 2.15) : -1.25;
                var body = $$$"""{"chart":{"result":[{"meta":{"regularMarketPrice":{{{price}}},"regularMarketChangePercent":{{{pct}}},"chartPreviousClose":400.0}}]}}""";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            }
            finally
            {
                Interlocked.Decrement(ref inflight);
            }
        }));

        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var plugin = new MarketPlugin(http, () => new MarketSettings(true, ["SPY", "QQQ"]));
        using var h = new PluginHarness(plugin, time);

        // Wait for OnInitialize's initial timer fetch to complete before asserting counts.
        await Eventually.TrueAsync(() => Volatile.Read(ref requests) >= 2);
        Assert.True(await plugin.RefreshAsync(force: true)); // blocked by 5s cooldown

        Assert.Equal(2, requests);
        Assert.True(maxInflight >= 2, $"Expected parallel requests, maxInflight={maxInflight}");
        Assert.All(urls, u => Assert.Contains("interval=1d&range=1d", u));

        var mk = h.State("market");
        var quotes = mk.GetProperty("quotes");
        Assert.Equal(2, quotes.GetArrayLength());
        Assert.Equal("SPY", quotes[0].GetProperty("symbol").GetString());
        Assert.Equal(0.42, quotes[0].GetProperty("changePct").GetDouble());
        Assert.Equal("QQQ", quotes[1].GetProperty("symbol").GetString());
        Assert.Equal(-1.25, quotes[1].GetProperty("changePct").GetDouble());

        // Still inside 5s cooldown: no HTTP call made.
        time.Advance(TimeSpan.FromSeconds(4));
        Assert.True(await plugin.RefreshAsync(force: true));
        Assert.Equal(2, requests);

        // Past 5s cooldown: fresh fetch runs and updates published state.
        round = 2;
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await plugin.RefreshAsync(force: true));
        Assert.Equal(4, requests);

        quotes = h.State("market").GetProperty("quotes");
        Assert.Equal(510.0, quotes[0].GetProperty("price").GetDouble());
        Assert.Equal(2.15, quotes[0].GetProperty("changePct").GetDouble());
    }

    private sealed class AsyncStubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }

    [Fact]
    public void Deck_runtime_resolves_world_clocks_and_skips_invalid_zones()
    {
        var clocks = DeckRuntime.ResolveWorldClocks(
            [new("UTC", "UTC"), new("Bad", "No/Such_Zone")],
            new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
        Assert.Single(clocks);
    }

    private sealed class FakeFocuser : IWindowFocuser
    {
        public bool FocusResult { get; set; }
        public int Calls { get; private set; }
        public bool TryFocusOrCycle(string target, bool isStoreApp) { Calls++; return FocusResult; }
    }

    private sealed class FakeClipboard : IClipboard
    {
        public string? Text { get; set; }
        public uint Seq { get; private set; } = 1;
        public uint SequenceNumber => Seq;
        public string? ReadText() => Text;
        public ClipboardMeta GetMetadata() => Text is null ? new("empty", 0) : new("text", Text.Length);
        public void Clear() { Text = null; Seq++; }
        public uint SetPrivateText(string? text) { Text = text; return ++Seq; }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
