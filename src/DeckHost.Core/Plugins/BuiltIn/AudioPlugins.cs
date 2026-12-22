using System.Text.Json;
using DeckHost.Core.Platform;
using Microsoft.Extensions.Logging;

namespace DeckHost.Core.Plugins.BuiltIn;

/// <summary>
/// Global mic mute (SPEC §3.2) on topic "mic". Mute/unmute are idempotent; all mic actions are allowed while the
/// PC is locked (muting in a meeting from the tablet must always work).
/// </summary>
public sealed class MicPlugin(Func<IMicController> createController) : DeckPluginBase
{
    private IMicController? _mic;

    public override PluginManifest Manifest { get; } = new("mic", "Microphone");
    public override IReadOnlyList<string> StateTopics { get; } = ["mic"];

    public override IReadOnlyList<DeckActionInfo> Actions { get; } =
    [
        new("mic.toggle", "Mic", AllowedWhenLocked: true),
        new("mic.mute", "Mute mic", Idempotent: true, AllowedWhenLocked: true),
        new("mic.unmute", "Unmute mic", Idempotent: true, AllowedWhenLocked: true),
    ];

    protected override void OnInitialize()
    {
        try
        {
            // Create on an MTA pool thread; Core Audio objects are free-threaded from there.
            _mic = Task.Run(createController).GetAwaiter().GetResult();
            _mic.Changed += Refresh;
        }
        catch (Exception ex)
        {
            Context.CreateLogger("DeckHost.Mic").LogWarning("Microphone control unavailable: {Message}", ex.Message);
        }
        Refresh();
    }

    internal void Refresh()
    {
        var s = Read();
        PublishIfChanged("mic", new { available = s.Available, muted = s.Muted, device = s.Device });
    }

    private MicState Read()
    {
        try { return _mic?.Read() ?? new MicState(false, false, null); }
        catch (Exception) { return new MicState(false, false, null); }
    }

    public override Task<ActionResult> ExecuteAsync(string actionId, JsonElement? args, CancellationToken ct)
    {
        if (_mic is null) return Task.FromResult(ActionResult.Fail(ResultCodes.Unsupported));
        var current = Read();
        if (!current.Available) return Task.FromResult(ActionResult.Fail(ResultCodes.Missing));
        bool? target = actionId switch
        {
            "mic.toggle" => !current.Muted,
            "mic.mute" => true,
            "mic.unmute" => false,
            _ => null,
        };
        if (target is not { } mute) return Task.FromResult(ActionResult.Fail(ResultCodes.UnknownAction));
        _mic.SetMute(mute);
        Refresh();
        return Task.FromResult(ActionResult.Success(new { muted = mute }));
    }

    public override void Dispose()
    {
        if (_mic is null) return;
        _mic.Changed -= Refresh;
        _mic.Dispose();
    }
}

/// <summary>
/// Per-app volume mixer (SPEC §3.3) on topic "mixer", polled every second (session volume changes have no
/// cheap global notification). Actions take args {"key": "master" | "&lt;process&gt;"}.
/// </summary>
public sealed class MixerPlugin(Func<IMixerController> createController, TimeSpan? interval = null, IIconSource? icons = null) : DeckPluginBase
{
    private readonly Func<string, string?> _icon = IconCache.Cached(icons);
    private readonly Dictionary<string, string> _icons = new(StringComparer.Ordinal);
    public const float Step = 0.10f;
    private readonly TimeSpan _interval = interval ?? TimeSpan.FromSeconds(1);
    private IMixerController? _mixer;
    private ITimer? _timer;
    private int _busy;

    public override PluginManifest Manifest { get; } = new("mixer", "Volume mixer");
    public override IReadOnlyList<string> StateTopics { get; } = ["mixer", "mixerIcons"];

    public override IReadOnlyList<DeckActionInfo> Actions { get; } =
    [
        new("mixer.up", "Volume +", AllowedWhenLocked: true),
        new("mixer.down", "Volume −", AllowedWhenLocked: true),
        new("mixer.mute", "Mute app", AllowedWhenLocked: true),
    ];

    protected override void OnInitialize()
    {
        try
        {
            _mixer = Task.Run(createController).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Context.CreateLogger("DeckHost.Mixer").LogWarning("Mixer unavailable: {Message}", ex.Message);
            Publish("mixer", new { available = false, entries = Array.Empty<object>() });
            return;
        }
        Tick();
        _timer = Context.Time.CreateTimer(_ => Tick(), null, _interval, _interval);
    }

    internal void Tick()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;
        try { PublishEntries(); }
        finally { Volatile.Write(ref _busy, 0); }
    }

    private IReadOnlyList<MixerEntry>? PublishEntries()
    {
        IReadOnlyList<MixerEntry> entries;
        try { entries = _mixer?.Read() ?? []; }
        catch (Exception) { entries = []; }
        PublishIcons(entries);
        PublishIfChanged("mixer", new
        {
            available = entries.Count > 0,
            entries = entries.Select(e => new { key = e.Key, name = e.Name, volume = Percent(e.Volume), muted = e.Muted }).ToArray(),
        });
        return entries;
    }

    /// <summary>Icons change rarely: only republished when an app with a new icon appears.</summary>
    private void PublishIcons(IReadOnlyList<MixerEntry> entries)
    {
        var added = false;
        lock (_icons)
        {
            foreach (var e in entries)
            {
                if (e.ExePath is null || _icons.ContainsKey(e.Key)) continue;
                if (_icon(e.ExePath) is not { } uri) continue;
                _icons[e.Key] = uri;
                added = true;
            }
            if (added) Publish("mixerIcons", new Dictionary<string, string>(_icons));
        }
    }

    private static int Percent(float v) => (int)MathF.Round(Math.Clamp(v, 0f, 1f) * 100f);

    public override Task<ActionResult> ExecuteAsync(string actionId, JsonElement? args, CancellationToken ct)
    {
        if (_mixer is null) return Task.FromResult(ActionResult.Fail(ResultCodes.Unsupported));
        if (args is not { ValueKind: JsonValueKind.Object } a
            || !a.TryGetProperty("key", out var k) || k.ValueKind != JsonValueKind.String
            || k.GetString() is not { Length: > 0 and <= 64 } key)
            return Task.FromResult(ActionResult.Fail(ResultCodes.BadArgs));

        var entry = _mixer.Read().FirstOrDefault(e => e.Key == key);
        if (entry is null) return Task.FromResult(ActionResult.Fail(ResultCodes.Missing));

        bool ok;
        switch (actionId)
        {
            case "mixer.up":
            case "mixer.down":
                var next = Math.Clamp(MathF.Round((entry.Volume + (actionId == "mixer.up" ? Step : -Step)) * 10f) / 10f, 0f, 1f);
                ok = _mixer.SetVolume(key, next);
                if (ok && entry.Muted && actionId == "mixer.up") _mixer.SetMute(key, false);
                break;
            case "mixer.mute":
                ok = _mixer.SetMute(key, !entry.Muted);
                break;
            default:
                return Task.FromResult(ActionResult.Fail(ResultCodes.UnknownAction));
        }
        if (!ok) return Task.FromResult(ActionResult.Fail(ResultCodes.Missing));
        var after = PublishEntries()?.FirstOrDefault(e => e.Key == key);
        return Task.FromResult(ActionResult.Success(after is null ? null : new { key, volume = Percent(after.Volume), muted = after.Muted }));
    }

    public override void Dispose()
    {
        _timer?.Dispose();
        _mixer?.Dispose();
    }
}
