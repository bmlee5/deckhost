using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace DeckHost.Core.Plugins;

public sealed record ActionRequest(string ActionId, string Id, double? T, string? ConfirmNonce, JsonElement? Args);

/// <summary>
/// The central action pipeline (SPEC §1-§3): immediate ack → dedupe → staleness TTL → registry lookup
/// → locked-PC policy → host confirmation → injection guard → execute (with timeout) → result into the ring buffer.
/// Every request gets exactly one ack and one result, even if the result is a refusal.
/// </summary>
public sealed class ActionDispatcher
{
    public static readonly TimeSpan StalenessTtl = TimeSpan.FromMilliseconds(1000);

    private readonly PluginRegistry _registry;
    private readonly WorkstationLock _lock;
    private readonly IInjectionGuard _injection;
    private readonly TimeProvider _time;
    private readonly TimeSpan _timeout;
    private readonly ResultRing _ring = new();
    private readonly ConfirmNonces _nonces;
    private readonly ILogger _log;

    public ActionDispatcher(PluginRegistry registry, WorkstationLock workstationLock, IInjectionGuard? injection,
        TimeProvider time, TimeSpan timeout, ILogger log)
    {
        _registry = registry;
        _lock = workstationLock;
        _injection = injection ?? new AllowInjection();
        _time = time;
        _timeout = timeout;
        _nonces = new ConfirmNonces(time);
        _log = log;
    }

    /// <summary>
    /// Sends the ack synchronously (before any work), then runs the action in the background.
    /// Returns the background task so callers/tests can await completion.
    /// </summary>
    public Task Dispatch(string deviceId, ActionRequest request, Action<object> send)
    {
        send(new { type = "ack", actionId = request.ActionId });

        var seen = _ring.TryBegin(deviceId, request.ActionId);
        if (seen is not null)
        {
            // Duplicate actionId: never execute twice. Re-send the outcome if we have it.
            if (seen.Result is { } stored) send(stored);
            return Task.CompletedTask;
        }
        // Injection target is captured on arrival (SPEC §3.4), before any queueing or awaiting.
        var capture = _registry.Find(request.Id) is { Info.RequiresInjection: true } ? _injection.Capture() : null;
        return Task.Run(() => RunAsync(deviceId, request, capture, send));
    }

    public object QueryResults(string deviceId, IEnumerable<string> actionIds, Guid bootId) => new
    {
        type = "queryResult",
        bootId,
        items = actionIds.Take(20).Select(id =>
        {
            var (status, result) = _ring.Query(deviceId, id);
            return new { actionId = id, status, result };
        }).ToArray(),
    };

    private async Task RunAsync(string deviceId, ActionRequest request, InjectionCapture? capture, Action<object> send)
    {
        var result = await EvaluateAsync(deviceId, request, capture);
        var message = ToMessage(request.ActionId, result);
        _ring.Complete(deviceId, request.ActionId, message);
        send(message);
    }

    private async Task<(ActionResult Result, string? Nonce)> EvaluateAsync(string deviceId, ActionRequest r, InjectionCapture? capture)
    {
        var nowMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
        if (r.T is not { } t || Math.Abs(nowMs - t) > StalenessTtl.TotalMilliseconds)
            return (ActionResult.Fail(ResultCodes.Stale), null);

        var action = _registry.Find(r.Id);
        if (action is null) return (ActionResult.Fail(ResultCodes.UnknownAction), null);
        var info = action.Info;

        if (!info.AllowedWhenLocked && _lock.IsLocked) return (ActionResult.Fail(ResultCodes.PcLocked), null);

        if (info.RequiresConfirm)
        {
            if (string.IsNullOrEmpty(r.ConfirmNonce))
                return (ActionResult.Fail(ResultCodes.ConfirmRequired), _nonces.Issue(deviceId, info.Id));
            switch (_nonces.Consume(r.ConfirmNonce, deviceId, info.Id))
            {
                case ConfirmNonces.Check.Invalid: return (ActionResult.Fail(ResultCodes.ConfirmInvalid), null);
                case ConfirmNonces.Check.TooFast: return (ActionResult.Fail(ResultCodes.ConfirmTooFast), null);
            }
        }

        if (info.RequiresInjection && capture?.BlockedCode is { } blocked) return (ActionResult.Fail(blocked), null);

        using var cts = new CancellationTokenSource(_timeout);
        Task<ActionResult>? work = null;
        try
        {
            work = info.RequiresInjection && action.Plugin is IInjectingPlugin injecting
                ? capture?.Target is { } target
                    ? injecting.ExecuteAsync(info.Id, r.Args, target, cts.Token)
                    : Task.FromResult(ActionResult.Fail(ResultCodes.Unsupported))
                : action.Plugin.ExecuteAsync(info.Id, r.Args, cts.Token);
            return (await work.WaitAsync(_timeout), null);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            _log.LogWarning("Action {Action} timed out", info.Id);
            _ = work?.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return (ActionResult.Fail(ResultCodes.Timeout), null);
        }
        catch (Exception ex)
        {
            _log.LogError("Action {Action} failed: {Type}: {Message}", info.Id, ex.GetType().Name, ex.Message);
            return (ActionResult.Fail(ResultCodes.Error), null);
        }
    }

    private static object ToMessage(string actionId, (ActionResult Result, string? Nonce) r) => new
    {
        type = "result",
        actionId,
        ok = r.Result.Ok,
        code = r.Result.Code,
        value = r.Result.Value,
        confirmNonce = r.Nonce,
        confirmExpiresInMs = r.Nonce is null ? (int?)null : (int)ConfirmNonces.Lifetime.TotalMilliseconds,
    };
}
