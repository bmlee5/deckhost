using System.Text.Json;
using DeckHost.Core.Allowlist;
using DeckHost.Core.Input;
using DeckHost.Core.Platform;
using Microsoft.Extensions.Logging;

namespace DeckHost.Core.Plugins.BuiltIn;

/// <summary>
/// Tray-defined hotkeys and clipboard snippets (SPEC §3.4). Every action needs injection: the dispatcher
/// captures the foreground window when the tap arrives, and <see cref="InjectionTarget.Send"/> re-checks it
/// (plus held modifiers) right before SendInput. Snippets are never logged.
/// </summary>
public sealed class InputPlugin : DeckPluginBase, IInjectingPlugin
{
    public static readonly TimeSpan RestoreDelay = TimeSpan.FromMilliseconds(300);
    private readonly AllowlistStore _store;
    private readonly IClipboard _clipboard;
    private readonly SemaphoreSlim _pasteGate = new(1, 1);

    public InputPlugin(AllowlistStore store, IClipboard clipboard)
    {
        _store = store;
        _clipboard = clipboard;
        _store.Changed += RaiseActionsChanged;
    }

    public override PluginManifest Manifest { get; } = new("input", "Hotkeys & snippets");
    public override IReadOnlyList<string> StateTopics { get; } = [];

    public override IReadOnlyList<DeckActionInfo> Actions =>
        _store.List()
            .Where(e => e.Kind is AllowlistKind.Hotkey or AllowlistKind.Snippet)
            .Select(e => new DeckActionInfo(e.Id, e.Label, RequiresInjection: true))
            .ToArray();

    /// <summary>Only reachable without a captured target (no real guard configured).</summary>
    public override Task<ActionResult> ExecuteAsync(string actionId, JsonElement? args, CancellationToken ct) =>
        Task.FromResult(ActionResult.Fail(ResultCodes.Unsupported));

    public async Task<ActionResult> ExecuteAsync(string actionId, JsonElement? args, InjectionTarget target, CancellationToken ct)
    {
        var entry = _store.Get(actionId);
        if (entry is null) return ActionResult.Fail(ResultCodes.UnknownAction);
        switch (entry.Kind)
        {
            case AllowlistKind.Hotkey:
                if (!KeyChord.TryParse(entry.Target, out var chord, out _)) return ActionResult.Fail(ResultCodes.Changed);
                return Outcome(target.Send(chord!.Strokes()));
            case AllowlistKind.Snippet:
                var text = SnippetVault.Unprotect(entry.Secret);
                if (text is null) return ActionResult.Fail(ResultCodes.Changed);
                return await PasteAsync(text, target);
            default:
                return ActionResult.Fail(ResultCodes.UnknownAction);
        }
    }

    /// <summary>
    /// Save the user's text clipboard, put the snippet on it (excluded from history/cloud/monitors), send Ctrl+V,
    /// then restore. On refusal restore immediately; otherwise restore after 300 ms, unless the clipboard changed
    /// in between (the user copied something, which must win).
    /// </summary>
    private async Task<ActionResult> PasteAsync(string text, InjectionTarget target)
    {
        await _pasteGate.WaitAsync();
        try
        {
            var prior = _clipboard.ReadText();
            var written = _clipboard.SetPrivateText(text);
            var refused = target.Send(KeyChord.CtrlV);
            if (refused is null)
                await Task.Delay(RestoreDelay, Context.Time); // not cancellable: the restore must happen
            if (_clipboard.SequenceNumber == written) _clipboard.SetPrivateText(prior);
            return Outcome(refused);
        }
        catch (InvalidOperationException ex)
        {
            Context.CreateLogger("DeckHost.Input").LogWarning("Clipboard unavailable: {Message}", ex.Message);
            return ActionResult.Fail(ResultCodes.Error);
        }
        finally
        {
            _pasteGate.Release();
        }
    }

    private static ActionResult Outcome(string? refused) =>
        refused is null ? ActionResult.Success() : ActionResult.Fail(refused);

    public override void Dispose()
    {
        _store.Changed -= RaiseActionsChanged;
        _pasteGate.Dispose();
    }
}
