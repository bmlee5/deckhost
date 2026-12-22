using System.Text.Json;

namespace DeckHost.Core.Plugins.BuiltIn;

/// <summary>Shared plumbing for built-in plugins.</summary>
public abstract class DeckPluginBase : IDeckPlugin
{
    public abstract PluginManifest Manifest { get; }
    public abstract IReadOnlyList<string> StateTopics { get; }
    public virtual IReadOnlyList<DeckActionInfo> Actions => [];

    public event Action<string, object>? StateChanged;
    public event Action? ActionsChanged;

    protected IDeckContext Context { get; private set; } = null!;

    public void Initialize(IDeckContext context)
    {
        Context = context;
        OnInitialize();
    }

    protected virtual void OnInitialize() { }

    public virtual Task<ActionResult> ExecuteAsync(string actionId, JsonElement? args, CancellationToken ct) =>
        Task.FromResult(ActionResult.Fail(ResultCodes.UnknownAction));

    protected void Publish(string topic, object state) => StateChanged?.Invoke(topic, state);
    protected void RaiseActionsChanged() => ActionsChanged?.Invoke();

    public virtual void Dispose() { }
}

/// <summary>debug.echo for the /debug page and tests.</summary>
public sealed class DebugPlugin : DeckPluginBase
{
    public override PluginManifest Manifest { get; } = new("debug", "Debug");
    public override IReadOnlyList<string> StateTopics { get; } = [];
    public override IReadOnlyList<DeckActionInfo> Actions { get; } =
        [new("debug.echo", "Echo", Idempotent: true, AllowedWhenLocked: true)];

    public override Task<ActionResult> ExecuteAsync(string actionId, JsonElement? args, CancellationToken ct) =>
        Task.FromResult(actionId == "debug.echo"
            ? ActionResult.Success(new { echo = args })
            : ActionResult.Fail(ResultCodes.UnknownAction));
}
