using System.Buffers.Text;
using System.Security.Cryptography;

namespace DeckHost.Core.Plugins;

/// <summary>
/// Last 20 action outcomes per boot (SPEC §1), keyed by (device, actionId). Used for dedupe (a repeated
/// actionId is never executed twice) and for reconnecting clients that ask what happened to a tap.
/// </summary>
internal sealed class ResultRing(int capacity = 20)
{
    private readonly object _gate = new();
    private readonly LinkedList<Entry> _order = new();
    private readonly Dictionary<(string, string), LinkedListNode<Entry>> _index = new();

    internal sealed class Entry(string deviceId, string actionId)
    {
        public string DeviceId { get; } = deviceId;
        public string ActionId { get; } = actionId;
        public object? Result { get; set; }
    }

    /// <summary>Registers a new action as pending; returns the existing entry if this actionId was seen.</summary>
    public Entry? TryBegin(string deviceId, string actionId)
    {
        lock (_gate)
        {
            if (_index.TryGetValue((deviceId, actionId), out var existing)) return existing.Value;
            var node = _order.AddLast(new Entry(deviceId, actionId));
            _index[(deviceId, actionId)] = node;
            while (_order.Count > capacity)
            {
                _index.Remove((_order.First!.Value.DeviceId, _order.First.Value.ActionId));
                _order.RemoveFirst();
            }
            return null;
        }
    }

    public void Complete(string deviceId, string actionId, object result)
    {
        lock (_gate)
            if (_index.TryGetValue((deviceId, actionId), out var node)) node.Value.Result = result;
    }

    /// <summary>"done" with the stored result, "pending", or "unknown" (evicted, never seen, or another boot).</summary>
    public (string Status, object? Result) Query(string deviceId, string actionId)
    {
        lock (_gate)
        {
            if (!_index.TryGetValue((deviceId, actionId), out var node)) return ("unknown", null);
            return node.Value.Result is { } r ? ("done", r) : ("pending", null);
        }
    }
}

/// <summary>
/// Host-enforced two-step confirmation (SPEC §2): one-time nonces bound to device + action,
/// valid from 200ms (anti ghost-tap) to 3s after issue.
/// </summary>
internal sealed class ConfirmNonces(TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan MinGap = TimeSpan.FromMilliseconds(200);

    private readonly object _gate = new();
    private readonly Dictionary<string, (string Device, string Action, DateTimeOffset IssuedAt)> _nonces = new(StringComparer.Ordinal);

    public enum Check { Valid, Invalid, TooFast }

    public string Issue(string deviceId, string actionDefId)
    {
        var nonce = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16));
        var now = time.GetUtcNow();
        lock (_gate)
        {
            foreach (var expired in _nonces.Where(kv => now - kv.Value.IssuedAt > Lifetime).Select(kv => kv.Key).ToList())
                _nonces.Remove(expired);
            _nonces[nonce] = (deviceId, actionDefId, now);
        }
        return nonce;
    }

    public Check Consume(string nonce, string deviceId, string actionDefId)
    {
        var now = time.GetUtcNow();
        lock (_gate)
        {
            if (!_nonces.TryGetValue(nonce, out var n)) return Check.Invalid;
            if (n.Device != deviceId || n.Action != actionDefId || now - n.IssuedAt > Lifetime)
            {
                _nonces.Remove(nonce);
                return Check.Invalid;
            }
            if (now - n.IssuedAt < MinGap) return Check.TooFast; // nonce stays valid for a deliberate second tap
            _nonces.Remove(nonce);
            return Check.Valid;
        }
    }
}

/// <summary>
/// Workstation lock state (SPEC §2): the session lock flag comes from the Tray (SessionSwitch events);
/// the secure-desktop probe covers UAC prompts, which raise no session event.
/// </summary>
public sealed class WorkstationLock(Func<bool>? secureDesktopProbe = null)
{
    private readonly Func<bool> _secureDesktop = secureDesktopProbe ?? (() => false);
    private volatile bool _sessionLocked;

    public event Action<bool>? Changed;

    public bool IsLocked => _sessionLocked || _secureDesktop();

    public void SetSessionLocked(bool locked)
    {
        if (_sessionLocked == locked) return;
        _sessionLocked = locked;
        Changed?.Invoke(IsLocked);
    }

    /// <summary>Re-evaluate the probe (called on a timer) and raise Changed if needed.</summary>
    public void Poll(ref bool lastKnown)
    {
        var now = IsLocked;
        if (now == lastKnown) return;
        lastKnown = now;
        Changed?.Invoke(now);
    }
}

/// <summary>
/// Outcome of the arrival-time capture for a RequiresInjection action: either a refusal code (ADMIN, ...)
/// or the target window that the plugin must inject into via <see cref="Input.InjectionTarget.Send"/>.
/// </summary>
public sealed record InjectionCapture(string? BlockedCode, Input.InjectionTarget? Target);

public interface IInjectionGuard
{
    InjectionCapture Capture();
}

/// <summary>Default when no real guard is configured (tests): nothing is blocked, and no target is available.</summary>
internal sealed class AllowInjection : IInjectionGuard
{
    public InjectionCapture Capture() => new(null, null);
}

/// <summary>Plugins that inject input receive the captured target (SPEC §3.4).</summary>
public interface IInjectingPlugin
{
    Task<ActionResult> ExecuteAsync(string actionId, System.Text.Json.JsonElement? args, Input.InjectionTarget target, CancellationToken ct);
}
