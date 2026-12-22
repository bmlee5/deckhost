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

    private void PublishHost() => Hub.Publish("host", new
    {
        name = Environment.MachineName,
        locked = _o.Lock.IsLocked,
        tzOffsetMin = (int)TimeZoneInfo.Local.GetUtcOffset(_o.Time.GetUtcNow()).TotalMinutes,
    });

    public void Dispose()
    {
        _lockPoll.Dispose();
        Registry.Dispose();
    }
}

internal sealed class NullNotifier : IHostNotifier
{
    public void Notify(string title, string text) { }
}
