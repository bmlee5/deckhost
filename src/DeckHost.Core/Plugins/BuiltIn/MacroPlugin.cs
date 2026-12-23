using System.Text.Json;
using DeckHost.Core.Allowlist;

namespace DeckHost.Core.Plugins.BuiltIn;

/// <summary>
/// Safe multi-action scene macros (SPEC §3): sequentially invokes already-allowlisted or built-in actions,
/// preserving lock, confirmation, and injection guards. Never allows recursive macros or power actions.
/// </summary>
public sealed class MacroPlugin : DeckPluginBase
{
    private readonly AllowlistStore _store;
    private readonly PluginRegistry _registry;
    private readonly WorkstationLock _lock;
    private readonly IInjectionGuard _injection;

    public MacroPlugin(AllowlistStore store, PluginRegistry registry, WorkstationLock workstationLock, IInjectionGuard? injection = null)
    {
        _store = store;
        _registry = registry;
        _lock = workstationLock;
        _injection = injection ?? new AllowInjection();
        _store.Changed += RaiseActionsChanged;
    }

    public override PluginManifest Manifest { get; } = new("macro", "Scenes & Macros");
    public override IReadOnlyList<string> StateTopics { get; } = [];

    public override IReadOnlyList<DeckActionInfo> Actions =>
        _store.List()
            .Where(e => e.Kind == AllowlistKind.Macro)
            .Select(e => new DeckActionInfo(e.Id, e.Label, AllowedWhenLocked: false))
            .ToArray();

    public override async Task<ActionResult> ExecuteAsync(string actionId, JsonElement? args, CancellationToken ct)
    {
        var entry = _store.Get(actionId);
        if (entry is null || entry.Kind != AllowlistKind.Macro || entry.Steps is not { Count: > 0 } steps)
            return ActionResult.Fail(ResultCodes.UnknownAction);

        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            if (step.ActionId.StartsWith("macro.", StringComparison.Ordinal))
                return ActionResult.Fail(ResultCodes.Unsupported);

            var target = _registry.Find(step.ActionId);
            if (target is null) return ActionResult.Fail(ResultCodes.Missing);
            if (target.Info.RequiresConfirm) return ActionResult.Fail(ResultCodes.Unsupported);
            if (!target.Info.AllowedWhenLocked && _lock.IsLocked) return ActionResult.Fail(ResultCodes.PcLocked);

            if (step.DelayMs > 0)
            {
                try { await Task.Delay(TimeSpan.FromMilliseconds(step.DelayMs), Context.Time, ct); }
                catch (OperationCanceledException) { return ActionResult.Fail(ResultCodes.Timeout); }
            }

            ActionResult result;
            if (target.Info.RequiresInjection && target.Plugin is IInjectingPlugin injecting)
            {
                var capture = _injection.Capture();
                if (capture.BlockedCode is { } blocked) return ActionResult.Fail(blocked);
                if (capture.Target is null) return ActionResult.Fail(ResultCodes.Unsupported);
                result = await injecting.ExecuteAsync(target.Info.Id, null, capture.Target, ct);
            }
            else
            {
                result = await target.Plugin.ExecuteAsync(target.Info.Id, null, ct);
            }

            if (!result.Ok) return result;
        }

        return ActionResult.Success(new { steps = steps.Count });
    }

    public override void Dispose() => _store.Changed -= RaiseActionsChanged;
}
