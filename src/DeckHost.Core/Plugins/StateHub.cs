using System.Text.Json;
using DeckHost.Core.Server;

namespace DeckHost.Core.Plugins;

public interface IStateSubscriber
{
    /// <summary>Queue a message for sending. Must not block.</summary>
    void Send(object message);
}

/// <summary>
/// Latest state per topic + a monotonic seq (SPEC §1). Snapshot-then-subscribe and publish both happen
/// under one lock, so every subscriber sees its snapshot first and then gap-free deltas in seq order.
/// </summary>
public sealed class StateHub(Guid bootId)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, JsonElement> _state = new(StringComparer.Ordinal);
    private readonly List<IStateSubscriber> _subscribers = [];
    private long _seq;

    public Guid BootId { get; } = bootId;

    public long Seq { get { lock (_gate) return _seq; } }

    public void Publish(string topic, object state)
    {
        var element = JsonSerializer.SerializeToElement(state, Protocol.Json);
        lock (_gate)
        {
            if (_state.TryGetValue(topic, out var previous) && JsonElement.DeepEquals(previous, element)) return;
            _state[topic] = element;
            var delta = new { type = "delta", seq = ++_seq, topic, state = element };
            foreach (var s in _subscribers) s.Send(delta);
        }
    }

    public JsonElement? Get(string topic)
    {
        lock (_gate) return _state.TryGetValue(topic, out var v) ? v : null;
    }

    public void Subscribe(IStateSubscriber subscriber)
    {
        lock (_gate)
        {
            subscriber.Send(SnapshotLocked());
            _subscribers.Add(subscriber);
        }
    }

    public void Unsubscribe(IStateSubscriber subscriber)
    {
        lock (_gate) _subscribers.Remove(subscriber);
    }

    /// <summary>Client-requested resync after a seq gap.</summary>
    public void Resync(IStateSubscriber subscriber)
    {
        lock (_gate) subscriber.Send(SnapshotLocked());
    }

    private object SnapshotLocked() => new
    {
        type = "snapshot",
        v = Protocol.Version,
        bootId = BootId,
        seq = _seq,
        state = new Dictionary<string, JsonElement>(_state),
    };
}
