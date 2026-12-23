using DeckHost.Core.Config;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DeckHost.Core.Plugins;

public sealed class DeckRuntimeOptions
{
    public TimeProvider Time { get; init; } = TimeProvider.System;
    public ILoggerFactory LoggerFactory { get; init; } = NullLoggerFactory.Instance;
    public IHostNotifier Notifier { get; init; } = new NullNotifier();
    public WorkstationLock Lock { get; init; } = new();
    public IInjectionGuard? InjectionGuard { get; init; }
    public Func<NightDimSettings>? NightDim { get; init; }
    public Func<IReadOnlyList<WorldClockEntry>>? WorldClocks { get; init; }
    public string? WebVersion { get; init; }
    /// <summary>Client result timeout is 5s; the host gives up slightly earlier so a TIMEOUT result still arrives.</summary>
    public TimeSpan ActionTimeout { get; init; } = TimeSpan.FromSeconds(4.5);
}

/// <summary>Composition root for everything the WebSocket sessions talk to.</summary>
public sealed class DeckRuntime : IDisposable, IDeckContext
{
    private readonly DeckRuntimeOptions _o;
    private readonly ITimer _lockPoll;
    private bool _lastLocked;

    public DeckRuntime(DeckRuntimeOptions? options = null)
    {
        _o = options ?? new DeckRuntimeOptions();
        BootId = Guid.NewGuid();
        Hub = new StateHub(BootId);
        Registry = new PluginRegistry(Hub, this);
        Dispatcher = new ActionDispatcher(Registry, _o.Lock, _o.InjectionGuard, _o.Time, _o.ActionTimeout,
            _o.LoggerFactory.CreateLogger("DeckHost.Actions"));

        _lastLocked = _o.Lock.IsLocked;
        _o.Lock.Changed += _ => PublishHost();
        _lockPoll = _o.Time.CreateTimer(_ => _o.Lock.Poll(ref _lastLocked), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        PublishHost();
    }

    public Guid BootId { get; }
    public StateHub Hub { get; }
    public PluginRegistry Registry { get; }
    public ActionDispatcher Dispatcher { get; }
    public WorkstationLock Lock => _o.Lock;

    // IDeckContext
    public TimeProvider Time => _o.Time;
    public IHostNotifier Notifier => _o.Notifier;
    public ILogger CreateLogger(string name) => _o.LoggerFactory.CreateLogger(name);

    public void PublishDeck(DeckConfig config) => Hub.Publish("deck", config);

    public void RefreshHost() => PublishHost();

    private void PublishHost()
    {
        var now = _o.Time.GetUtcNow();
        var dim = _o.NightDim?.Invoke() ?? new NightDimSettings();
        var clocks = ResolveWorldClocks(_o.WorldClocks?.Invoke(), now);
        Hub.Publish("host", new
        {
            name = Environment.MachineName,
            locked = _o.Lock.IsLocked,
            tzOffsetMin = (int)TimeZoneInfo.Local.GetUtcOffset(now).TotalMinutes,
            webVersion = _o.WebVersion,
            nightDim = new
            {
                enabled = dim.Enabled,
                startHour = Math.Clamp(dim.StartHour, 0, 23),
                endHour = Math.Clamp(dim.EndHour, 0, 23),
                dimOnLock = dim.DimOnLock,
            },
            worldClocks = clocks,
        });
    }

    internal static object[] ResolveWorldClocks(IReadOnlyList<WorldClockEntry>? entries, DateTimeOffset now)
    {
        if (entries is null || entries.Count == 0) return [];
        var list = new List<object>(Math.Min(3, entries.Count));
        foreach (var e in entries.Take(3))
        {
            var label = e.Label?.Trim() ?? "";
            if (label.Length == 0 || string.IsNullOrWhiteSpace(e.TimeZoneId)) continue;
            try
            {
                var tz = TimeZoneInfo.FindSystemTimeZoneById(e.TimeZoneId.Trim());
                list.Add(new { label = label.Length > 8 ? label[..8] : label, offsetMin = (int)tz.GetUtcOffset(now).TotalMinutes });
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        }
        return [.. list];
    }

    public void Dispose()
    {
        _lockPoll.Dispose();
        Registry.Dispose();
    }

    public static string? ComputeWebVersion(string webRoot)
    {
        string[] files = ["index.html", "app.css", "app.js", "core.js", "icons.js"];
        try
        {
            if (!Directory.Exists(webRoot)) return null;
            using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            var any = false;
            foreach (var f in files)
            {
                var path = Path.Combine(webRoot, f);
                if (!File.Exists(path)) continue;
                sha.AppendData(File.ReadAllBytes(path));
                any = true;
            }
            return any ? Convert.ToHexStringLower(sha.GetHashAndReset())[..12] : null;
        }
        catch (IOException) { return null; }
    }
}

internal sealed class NullNotifier : IHostNotifier
{
    public void Notify(string title, string text) { }
}
