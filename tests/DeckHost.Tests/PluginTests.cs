using System.ComponentModel;
using System.Net;
using System.Text;
using System.Text.Json;
using DeckHost.Core.Allowlist;
using DeckHost.Core.Platform;
using DeckHost.Core.Plugins;
using DeckHost.Core.Plugins.BuiltIn;
using Microsoft.Extensions.Time.Testing;

namespace DeckHost.Tests;

internal sealed class RecordingNotifier : IHostNotifier
{
    public List<string> Messages { get; } = [];
    public void Notify(string title, string text) { lock (Messages) Messages.Add($"{title}: {text}"); }
}

/// <summary>Registers one plugin into a fake-time runtime and reads its published topics.</summary>
internal sealed class PluginHarness : IDisposable
{
    public PluginHarness(IDeckPlugin plugin, FakeTimeProvider? time = null)
    {
        Time = time ?? new FakeTimeProvider(new DateTimeOffset(2026, 12, 22, 15, 0, 0, TimeSpan.Zero));
        Runtime = new DeckRuntime(new DeckRuntimeOptions { Time = Time, Notifier = Notifier });
        Runtime.Registry.Add(plugin);
    }

    public FakeTimeProvider Time { get; }
    public RecordingNotifier Notifier { get; } = new();
    public DeckRuntime Runtime { get; }

    public JsonElement State(string topic) => Runtime.Hub.Get(topic) ?? throw new InvalidOperationException($"no {topic} state");

    public void Dispose() => Runtime.Dispose();
}

internal sealed class StubHttp : HttpMessageHandler
{
    public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.OK);
    public List<Uri> Requests { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        lock (Requests) Requests.Add(request.RequestUri!);
        return Task.FromResult(Respond(request));
    }

    public static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

public sealed class WeatherPluginTests
{
    private const string Forecast = """
        {"current":{"time":"2026-12-22T14:15","temperature_2m":29.2,"weather_code":3,"is_day":1,"wind_speed_10m":2.2,"relative_humidity_2m":47},
         "daily":{"time":["2026-12-22"],"temperature_2m_max":[31.6],"temperature_2m_min":[21.3]}}
        """;

    private static (PluginHarness H, WeatherPlugin P, StubHttp Http) Create(Func<WeatherLocation>? location = null)
    {
        var http = new StubHttp { Respond = _ => StubHttp.Json(Forecast) };
        var plugin = new WeatherPlugin(new HttpClient(http), location ?? (() => WeatherLocation.Default));
        return (new PluginHarness(plugin), plugin, http);
    }

    [Fact]
    public async Task Reading_is_published_in_fahrenheit_for_aurora()
    {
        var (h, p, http) = Create();
        using var _ = h;
        await p.RefreshAsync(force: false);

        var s = h.State("weather");
        Assert.True(s.GetProperty("available").GetBoolean());
        Assert.False(s.GetProperty("stale").GetBoolean());
        Assert.Equal(29, s.GetProperty("temp").GetDouble());
        Assert.Equal("F", s.GetProperty("unit").GetString());
        Assert.Equal("Overcast", s.GetProperty("condition").GetString());
        Assert.Equal(32, s.GetProperty("high").GetDouble());
        Assert.Equal("Aurora, CO", s.GetProperty("location").GetString());

        var url = http.Requests.Single().ToString();
        Assert.Contains("latitude=39.5965", url);
        Assert.Contains("longitude=-104.7148", url);
        Assert.Contains("temperature_unit=fahrenheit", url);
    }

    [Fact]
    public async Task Cache_holds_for_15_minutes()
    {
        var (h, p, http) = Create();
        using var _ = h;
        await p.RefreshAsync(false);
        h.Time.Advance(TimeSpan.FromMinutes(10));
        await p.RefreshAsync(false);
        Assert.Single(http.Requests);

        h.Time.Advance(TimeSpan.FromMinutes(6));
        await p.RefreshAsync(false);
        Assert.Equal(2, http.Requests.Count);
    }

    [Fact]
    public async Task Failure_keeps_last_reading_and_marks_it_stale_then_recovers()
    {
        var (h, p, http) = Create();
        using var _ = h;
        await p.RefreshAsync(false);

        http.Respond = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        h.Time.Advance(TimeSpan.FromMinutes(16));
        Assert.False(await p.RefreshAsync(false));
        var stale = h.State("weather");
        Assert.True(stale.GetProperty("stale").GetBoolean());
        Assert.Equal(29, stale.GetProperty("temp").GetDouble());

        http.Respond = _ => StubHttp.Json(Forecast);
        h.Time.Advance(TimeSpan.FromMinutes(2.5)); // retry window after a failure
        Assert.True(await p.RefreshAsync(false));
        Assert.False(h.State("weather").GetProperty("stale").GetBoolean());
    }

    [Fact]
    public async Task Changing_location_fetches_immediately()
    {
        var loc = WeatherLocation.Default;
        var (h, p, http) = Create(() => loc);
        using var _ = h;
        await p.RefreshAsync(false);
        loc = new WeatherLocation("Denver, CO", 39.7392, -104.9903);
        await p.RefreshAsync(false);
        Assert.Equal(2, http.Requests.Count);
        Assert.Equal("Denver, CO", h.State("weather").GetProperty("location").GetString());
    }

    [Fact]
    public async Task Geocoding_ignores_zip_codes()
    {
        var http = new StubHttp { Respond = _ => StubHttp.Json(
            """{"results":[{"name":"Aurora","admin1":"Colorado","country":"United States","latitude":39.72943,"longitude":-104.83192}]}""") };
        var results = await WeatherPlugin.GeocodeAsync(new HttpClient(http), "Aurora 80016");
        Assert.Contains("name=Aurora", http.Requests.Single().Query);
        Assert.DoesNotContain("80016", http.Requests.Single().Query);
        Assert.Equal("Aurora, Colorado, United States", results.Single().Display);
    }

    [Theory]
    [InlineData(0, "Clear")]
    [InlineData(61, "Rain")]
    [InlineData(75, "Heavy snow")]
    [InlineData(95, "Thunderstorm")]
    [InlineData(42, "Unknown")]
    public void Weather_codes_have_short_english_labels(int code, string label)
    {
        Assert.Equal(label, WeatherPlugin.Describe(code));
        Assert.True(label.Length <= 12);
    }
}

public sealed class PomodoroPluginTests
{
    private static (PluginHarness H, PomodoroPlugin P) Create(int work = 25, int brk = 5)
    {
        var p = new PomodoroPlugin(() => new PomodoroSettings(work, brk));
        return (new PluginHarness(p), p);
    }

    private static Task Run(IDeckPlugin p, string id) => p.ExecuteAsync(id, null, CancellationToken.None);

    [Fact]
    public async Task Defaults_are_25_and_5_minutes()
    {
        var (h, p) = Create();
        using var _ = h;
        var s = h.State("pomodoro");
        Assert.Equal("idle", s.GetProperty("phase").GetString());
        Assert.Equal(25, s.GetProperty("workMin").GetInt32());
        Assert.Equal(5, s.GetProperty("breakMin").GetInt32());
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Work_runs_into_break_then_idle_with_alerts_and_notifications()
    {
        var (h, p) = Create();
        using var _ = h;
        await Run(p, "pomodoro.toggle");
        var s = h.State("pomodoro");
        Assert.Equal("work", s.GetProperty("phase").GetString());
        Assert.Equal(h.Time.GetUtcNow().AddMinutes(25).ToUnixTimeMilliseconds(), s.GetProperty("endsAt").GetInt64());

        h.Time.Advance(TimeSpan.FromMinutes(25));
        s = h.State("pomodoro");
        Assert.Equal("break", s.GetProperty("phase").GetString());
        Assert.Equal(1, s.GetProperty("completedToday").GetInt32());
        Assert.Equal(1, s.GetProperty("alertSeq").GetInt32());
        Assert.Equal("workDone", s.GetProperty("alertKind").GetString());

        h.Time.Advance(TimeSpan.FromMinutes(5));
        s = h.State("pomodoro");
        Assert.Equal("idle", s.GetProperty("phase").GetString());
        Assert.Equal(2, s.GetProperty("alertSeq").GetInt32());
        Assert.Equal(2, h.Notifier.Messages.Count);
    }

    [Fact]
    public async Task Pause_keeps_remaining_time_and_survives_without_ticking()
    {
        var (h, p) = Create();
        using var _ = h;
        await Run(p, "pomodoro.toggle");
        h.Time.Advance(TimeSpan.FromMinutes(10));
        await Run(p, "pomodoro.toggle"); // pause
        var paused = h.State("pomodoro");
        Assert.False(paused.GetProperty("running").GetBoolean());
        Assert.Equal(15 * 60_000, paused.GetProperty("remainingMs").GetInt64());

        h.Time.Advance(TimeSpan.FromHours(1)); // nothing completes while paused
        Assert.Equal("work", h.State("pomodoro").GetProperty("phase").GetString());

        await Run(p, "pomodoro.toggle"); // resume
        h.Time.Advance(TimeSpan.FromMinutes(15));
        Assert.Equal("break", h.State("pomodoro").GetProperty("phase").GetString());
    }

    [Fact]
    public async Task Skip_and_reset()
    {
        var (h, p) = Create();
        using var _ = h;
        await Run(p, "pomodoro.toggle");
        await Run(p, "pomodoro.skip");
        Assert.Equal("break", h.State("pomodoro").GetProperty("phase").GetString());
        Assert.Empty(h.Notifier.Messages); // skips don't notify
        await Run(p, "pomodoro.reset");
        Assert.Equal("idle", h.State("pomodoro").GetProperty("phase").GetString());
    }
}

internal sealed class FakePower(bool s3) : IPowerApi
{
    public PowerCapabilities Capabilities { get; } = new(s3, !s3);
    public int Locks, Sleeps, DisplayOffs;
    public void Lock() => Locks++;
    public bool Sleep() { Interlocked.Increment(ref Sleeps); return true; }
    public void DisplayOff() => DisplayOffs++;
}

public sealed class PowerPluginTests
{
    [Fact]
    public void All_power_actions_require_confirmation()
    {
        var p = new PowerPlugin(new FakePower(true));
        Assert.All(p.Actions, a => Assert.True(a.RequiresConfirm));
        Assert.All(p.Actions, a => Assert.False(a.AllowedWhenLocked));
    }

    [Fact]
    public async Task S3_machine_sleeps_after_publishing_asleep()
    {
        var power = new FakePower(s3: true);
        var p = new PowerPlugin(power, sleepDelay: TimeSpan.FromMilliseconds(50));
        using var h = new PluginHarness(p);
        Assert.True(h.State("power").GetProperty("sleep").GetBoolean());
        Assert.True(h.State("power").GetProperty("displayOff").GetBoolean());

        var r = await p.ExecuteAsync("power.sleep", null, CancellationToken.None);
        Assert.True(r.Ok);
        Assert.True(h.State("power").GetProperty("asleep").GetBoolean());
        await Eventually.TrueAsync(() => Volatile.Read(ref power.Sleeps) == 1);

        p.OnResumed();
        Assert.False(h.State("power").GetProperty("asleep").GetBoolean());
    }

    [Fact]
    public async Task Display_off_works_on_s3_machines_too_and_locks()
    {
        var power = new FakePower(s3: true);
        var p = new PowerPlugin(power);
        using var h = new PluginHarness(p);
        Assert.True((await p.ExecuteAsync("power.displayOff", null, CancellationToken.None)).Ok);
        Assert.Equal(1, power.DisplayOffs);
        Assert.Equal(0, power.Sleeps);
    }

    [Fact]
    public async Task Modern_standby_machine_gets_display_off_instead_of_sleep()
    {
        var power = new FakePower(s3: false);
        var p = new PowerPlugin(power);
        using var h = new PluginHarness(p);
        Assert.True(h.State("power").GetProperty("displayOff").GetBoolean());
        Assert.Equal(ResultCodes.Unsupported, (await p.ExecuteAsync("power.sleep", null, CancellationToken.None)).Code);
        Assert.True((await p.ExecuteAsync("power.displayOff", null, CancellationToken.None)).Ok);
        Assert.Equal(1, power.DisplayOffs);
        Assert.Equal(0, power.Sleeps);
    }

    [Fact]
    public async Task Lock_locks()
    {
        var power = new FakePower(true);
        var p = new PowerPlugin(power);
        using var h = new PluginHarness(p);
        Assert.True((await p.ExecuteAsync("power.lock", null, CancellationToken.None)).Ok);
        Assert.Equal(1, power.Locks);
    }
}

internal sealed class FakeLauncher : IProcessLauncher
{
    public List<string> Calls { get; } = [];
    public Exception? Throw { get; set; }
    public void StartExecutable(string path) { if (Throw is not null) throw Throw; Calls.Add("exe:" + path); }
    public void StartPackagedApp(string aumid) { if (Throw is not null) throw Throw; Calls.Add("store:" + aumid); }
    public void OpenFolder(string path) => Calls.Add("folder:" + path);
    public void OpenUrl(Uri url) => Calls.Add("url:" + url.AbsoluteUri);
}

public sealed class LauncherPluginTests : IDisposable
{
    private readonly string _dir = TempDir.Create();
    private readonly AllowlistStore _store;
    private readonly FakeLauncher _launcher = new();
    private readonly LauncherPlugin _plugin;
    private readonly PluginHarness _h;

    public LauncherPluginTests()
    {
        _store = new AllowlistStore(Path.Combine(_dir, "allowlist.json"));
        _plugin = new LauncherPlugin(_store, _launcher);
        _h = new PluginHarness(_plugin);
    }

    public void Dispose()
    {
        _h.Dispose();
        TempDir.Delete(_dir);
    }

    private Task<ActionResult> Run(string id) => _plugin.ExecuteAsync(id, null, CancellationToken.None);

    [Fact]
    public async Task Approved_entries_launch_through_the_right_path()
    {
        var app = _store.AddApp("Cmd", Path.Combine(Environment.SystemDirectory, "cmd.exe"));
        var folder = _store.AddFolder("Temp", _dir);
        var url = _store.AddUrl("Mail", "https://mail.example.com/");

        Assert.True((await Run(app.Id)).Ok);
        Assert.True((await Run(folder.Id)).Ok);
        Assert.True((await Run(url.Id)).Ok);
        Assert.Equal(["exe:" + app.Target, "folder:" + folder.Target, "url:https://mail.example.com/"], _launcher.Calls);
    }

    [Fact]
    public async Task Swapped_binary_is_refused_with_changed_and_never_launched()
    {
        var exe = Path.Combine(_dir, "tool.exe");
        File.WriteAllBytes(exe, [0x4D, 0x5A, 1]);
        var entry = _store.AddApp("Tool", exe);
        File.WriteAllBytes(exe, [0x4D, 0x5A, 2]);

        Assert.Equal(ResultCodes.Changed, (await Run(entry.Id)).Code);
        Assert.Empty(_launcher.Calls);
    }

    [Fact]
    public async Task Deleted_binary_is_missing()
    {
        var exe = Path.Combine(_dir, "gone.exe");
        File.WriteAllBytes(exe, [0x4D, 0x5A]);
        var entry = _store.AddApp("Gone", exe);
        File.Delete(exe);
        Assert.Equal(ResultCodes.Missing, (await Run(entry.Id)).Code);
    }

    [Fact]
    public async Task Elevation_required_maps_to_needs_admin()
    {
        var entry = _store.AddApp("Cmd", Path.Combine(Environment.SystemDirectory, "cmd.exe"));
        _launcher.Throw = new Win32Exception(740);
        Assert.Equal(ResultCodes.NeedsAdmin, (await Run(entry.Id)).Code);
    }

    [Fact]
    public void Catalog_follows_the_allowlist()
    {
        var before = _h.State("catalog").GetArrayLength();
        var entry = _store.AddUrl("Docs", "https://docs.example.com/");
        Assert.Equal(before + 1, _h.State("catalog").GetArrayLength());
        Assert.Contains(entry.Id, _h.Runtime.Registry.KnownActionIds());
        _store.Remove(entry.Id);
        Assert.Equal(before, _h.State("catalog").GetArrayLength());
    }
}

public sealed class SystemPluginTests
{
    [Fact]
    public void Real_pdh_sampler_returns_sane_values()
    {
        using var sampler = new PdhSystemSampler();
        Assert.Null(sampler.Sample()); // priming call
        Thread.Sleep(1100);
        var s = sampler.Sample();
        Assert.NotNull(s);
        Assert.InRange(s.CpuPercent, 0, 100);
        Assert.InRange(s.DiskActivePercent, 0, 100);
        Assert.InRange(s.RamPercent, 1, 100);
        Assert.True(s.RamTotalGb > 0.5);
        Assert.True(s.NetDownBytesPerSec >= 0);
    }

    private sealed class FixedSampler : ISystemSampler
    {
        public SystemSample? Sample() => new(12.5, 40, 6.4, 16, 3, 1000, 200);
        public void Dispose() { }
    }

    [Fact]
    public void Plugin_publishes_samples_on_its_interval()
    {
        var p = new SystemPlugin(() => new FixedSampler(), TimeSpan.FromSeconds(2));
        using var h = new PluginHarness(p);
        Assert.Null(h.Runtime.Hub.Get("system"));
        h.Time.Advance(TimeSpan.FromSeconds(2));
        var s = h.State("system");
        Assert.Equal(12.5, s.GetProperty("cpu").GetDouble());
        Assert.Equal(16, s.GetProperty("ramTotalGb").GetDouble());
    }

    [Fact]
    public async Task Task_manager_action_opens_it_and_reports_failures()
    {
        var opened = 0;
        var p = new SystemPlugin(() => new FixedSampler(), openTaskManager: () => opened++);
        using var h = new PluginHarness(p);
        var info = Assert.Single(p.Actions);
        Assert.Equal("system.taskManager", info.Id);
        Assert.False(info.AllowedWhenLocked);          // the dispatcher refuses it with PC_LOCKED while locked
        Assert.False(info.RequiresInjection);

        Assert.True((await p.ExecuteAsync("system.taskManager", null, CancellationToken.None)).Ok);
        Assert.Equal(1, opened);
        Assert.Equal(ResultCodes.UnknownAction, (await p.ExecuteAsync("system.other", null, CancellationToken.None)).Code);

        var refused = new SystemPlugin(() => new FixedSampler(), openTaskManager: () => throw new System.ComponentModel.Win32Exception(1223));
        using var h2 = new PluginHarness(refused);
        Assert.Equal(ResultCodes.Error, (await refused.ExecuteAsync("system.taskManager", null, CancellationToken.None)).Code);

        var none = new SystemPlugin(() => new FixedSampler());
        using var h3 = new PluginHarness(none);
        Assert.Equal(ResultCodes.Unsupported, (await none.ExecuteAsync("system.taskManager", null, CancellationToken.None)).Code);
    }
}
