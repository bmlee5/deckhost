using System.Text.Json;
using DeckHost.Core.Platform;
using Microsoft.Extensions.Logging;

namespace DeckHost.Core.Plugins.BuiltIn;

/// <summary>Now playing + transport via SMTC (SPEC §3.3) on topic "media". Allowed while locked.</summary>
public sealed class MediaPlugin(Func<Task<IMediaController>> createController) : DeckPluginBase
{
    private IMediaController? _media;
    private int _refreshing;

    public override PluginManifest Manifest { get; } = new("media", "Media");
    public override IReadOnlyList<string> StateTopics { get; } = ["media"];

    public override IReadOnlyList<DeckActionInfo> Actions { get; } =
    [
        new("media.playPause", "Play/Pause", AllowedWhenLocked: true),
        new("media.next", "Next", AllowedWhenLocked: true),
        new("media.prev", "Previous", AllowedWhenLocked: true),
    ];

    /// <summary>Completes once the controller is bound (or failed); for tests.</summary>
    internal Task Ready { get; private set; } = Task.CompletedTask;

    protected override void OnInitialize()
    {
        PublishIfChanged("media", Unavailable);
        Ready = Task.Run(async () =>
        {
            try
            {
                _media = await createController();
                _media.Changed += () => _ = RefreshAsync();
                await RefreshAsync();
            }
            catch (Exception ex)
            {
                Context.CreateLogger("DeckHost.Media").LogWarning("Media controls unavailable: {Message}", ex.Message);
            }
        });
    }

    private static readonly object Unavailable = Shape(new MediaState(false, null, null, null, false, false, false));

    private static object Shape(MediaState s) => new
    {
        available = s.Available,
        title = s.Title,
        artist = s.Artist,
        app = s.App,
        playing = s.Playing,
        canNext = s.CanNext,
        canPrev = s.CanPrevious,
    };

    internal async Task RefreshAsync()
    {
        // SMTC raises bursts of events (properties + playback); coalesce overlapping refreshes.
        if (Interlocked.Exchange(ref _refreshing, 1) == 1) return;
        try
        {
            if (_media is null) return;
            MediaState s;
            try { s = await _media.ReadAsync(); }
            catch (Exception) { s = new MediaState(false, null, null, null, false, false, false); }
            PublishIfChanged("media", Shape(s));
        }
        finally { Volatile.Write(ref _refreshing, 0); }
    }

    public override async Task<ActionResult> ExecuteAsync(string actionId, JsonElement? args, CancellationToken ct)
    {
        if (_media is null) return ActionResult.Fail(ResultCodes.Unsupported);
        Func<Task<bool>>? op = actionId switch
        {
            "media.playPause" => _media.PlayPauseAsync,
            "media.next" => _media.NextAsync,
            "media.prev" => _media.PreviousAsync,
            _ => null,
        };
        if (op is null) return ActionResult.Fail(ResultCodes.UnknownAction);
        var ok = await op();
        await RefreshAsync();
        return ok ? ActionResult.Success() : ActionResult.Fail(ResultCodes.Missing);
    }

    public override void Dispose() => _media?.Dispose();
}
