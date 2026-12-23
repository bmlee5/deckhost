using System.Text.Json;
using DeckHost.Core.Platform;
using Microsoft.Extensions.Logging;

namespace DeckHost.Core.Plugins.BuiltIn;

/// <summary>
/// Clipboard status metadata (never text content!) and one-tap wipe (SPEC §3).
/// Polls the cheap GetClipboardSequenceNumber counter every 1.5s.
/// </summary>
public sealed class ClipboardPlugin(IClipboard clipboard, TimeSpan? interval = null) : DeckPluginBase
{
    private readonly TimeSpan _interval = interval ?? TimeSpan.FromMilliseconds(1500);
    private ITimer? _timer;
    private uint? _lastSeq;

    public override PluginManifest Manifest { get; } = new("clipboard", "Clipboard");
    public override IReadOnlyList<string> StateTopics { get; } = ["clipboard"];

    public override IReadOnlyList<DeckActionInfo> Actions { get; } =
        [new("clipboard.clear", "Clear Clip", Idempotent: true, AllowedWhenLocked: false)];

    protected override void OnInitialize()
    {
        Tick();
        _timer = Context.Time.CreateTimer(_ => Tick(), null, _interval, _interval);
    }

    internal void Tick()
    {
        uint seq;
        try { seq = clipboard.SequenceNumber; }
        catch (Exception) { return; }
        if (_lastSeq == seq) return;
        _lastSeq = seq;
        PublishMeta();
    }

    private void PublishMeta()
    {
        ClipboardMeta meta;
        try { meta = clipboard.GetMetadata(); }
        catch (Exception) { return; }
        PublishIfChanged("clipboard", new { kind = meta.Kind, chars = meta.Chars });
    }

    public override Task<ActionResult> ExecuteAsync(string actionId, JsonElement? args, CancellationToken ct)
    {
        if (actionId != "clipboard.clear") return Task.FromResult(ActionResult.Fail(ResultCodes.UnknownAction));
        try
        {
            clipboard.Clear();
            _lastSeq = clipboard.SequenceNumber;
            Publish("clipboard", new { kind = "empty", chars = 0 });
            return Task.FromResult(ActionResult.Success());
        }
        catch (InvalidOperationException ex)
        {
            Context.CreateLogger("DeckHost.Clipboard").LogWarning("Clipboard clear failed: {Message}", ex.Message);
            return Task.FromResult(ActionResult.Fail(ResultCodes.Error));
        }
    }

    public override void Dispose() => _timer?.Dispose();
}
