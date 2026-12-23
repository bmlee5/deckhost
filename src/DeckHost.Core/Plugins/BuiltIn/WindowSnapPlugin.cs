using System.Text.Json;
using DeckHost.Core.Input;

namespace DeckHost.Core.Plugins.BuiltIn;

/// <summary>
/// Built-in window snapping and virtual desktop switcher actions via guarded scancode injection
/// (Win+Left/Right/Up, Win+Shift+Right, Ctrl+Win+Left/Right/D).
/// Inherits UIPI/ADMIN, focus-drift, and held-modifier guards automatically.
/// </summary>
public sealed class WindowSnapPlugin : DeckPluginBase, IInjectingPlugin
{
    private static readonly Dictionary<string, string> Chords = new(StringComparer.Ordinal)
    {
        ["window.snapLeft"] = "Win+Left",
        ["window.snapRight"] = "Win+Right",
        ["window.maximize"] = "Win+Up",
        ["window.nextMonitor"] = "Win+Shift+Right",
        ["desktop.prev"] = "Ctrl+Win+Left",
        ["desktop.next"] = "Ctrl+Win+Right",
        ["desktop.new"] = "Ctrl+Win+D",
    };

    public override PluginManifest Manifest { get; } = new("window", "Windows & Desktops");
    public override IReadOnlyList<string> StateTopics { get; } = [];

    public override IReadOnlyList<DeckActionInfo> Actions { get; } =
    [
        new("window.snapLeft", "Snap Left", RequiresInjection: true),
        new("window.snapRight", "Snap Right", RequiresInjection: true),
        new("window.maximize", "Maximize", RequiresInjection: true),
        new("window.nextMonitor", "Next Screen", RequiresInjection: true),
        new("desktop.prev", "Prev Desk", RequiresInjection: true),
        new("desktop.next", "Next Desk", RequiresInjection: true),
        new("desktop.new", "New Desk", RequiresInjection: true),
    ];

    public override Task<ActionResult> ExecuteAsync(string actionId, JsonElement? args, CancellationToken ct) =>
        Task.FromResult(ActionResult.Fail(ResultCodes.Unsupported));

    public Task<ActionResult> ExecuteAsync(string actionId, JsonElement? args, InjectionTarget target, CancellationToken ct)
    {
        if (!Chords.TryGetValue(actionId, out var spec))
            return Task.FromResult(ActionResult.Fail(ResultCodes.UnknownAction));
        if (!KeyChord.TryParse(spec, out var chord, out _))
            return Task.FromResult(ActionResult.Fail(ResultCodes.Error));
        var refused = target.Send(chord!.Strokes());
        return Task.FromResult(refused is null ? ActionResult.Success() : ActionResult.Fail(refused));
    }
}
