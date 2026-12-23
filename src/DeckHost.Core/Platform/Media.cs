using Windows.Foundation;
using Windows.Media.Control;

namespace DeckHost.Core.Platform;

public sealed record MediaState(bool Available, string? Title, string? Artist, string? App, bool Playing, bool CanNext, bool CanPrevious);

public interface IMediaController : IDisposable
{
    Task<MediaState> ReadAsync();
    Task<bool> PlayPauseAsync();
    Task<bool> NextAsync();
    Task<bool> PreviousAsync();
    event Action? Changed;
}

/// <summary>Now playing + transport via Windows SMTC (SPEC §3.3). Works unpackaged on Windows 10 19041+.</summary>
public sealed class SmtcMedia : IMediaController
{
    private readonly object _gate = new();
    private TypedEventHandler<GlobalSystemMediaTransportControlsSessionManager, CurrentSessionChangedEventArgs>? _currentChanged;
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _session;

    public event Action? Changed;

    public static async Task<SmtcMedia> CreateAsync()
    {
        var media = new SmtcMedia { _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync() };
        media._currentChanged = (_, _) => media.Rebind();
        media._manager.CurrentSessionChanged += media._currentChanged;
        media.Rebind();
        return media;
    }

    private void Rebind()
    {
        lock (_gate)
        {
            if (_session is not null)
            {
                _session.MediaPropertiesChanged -= OnSessionChanged;
                _session.PlaybackInfoChanged -= OnSessionChanged;
            }
            _session = _manager?.GetCurrentSession();
            if (_session is not null)
            {
                _session.MediaPropertiesChanged += OnSessionChanged;
                _session.PlaybackInfoChanged += OnSessionChanged;
            }
        }
        Changed?.Invoke();
    }

    private void OnSessionChanged<T>(GlobalSystemMediaTransportControlsSession sender, T args) => Changed?.Invoke();

    public async Task<MediaState> ReadAsync()
    {
        GlobalSystemMediaTransportControlsSession? s;
        lock (_gate) s = _session;
        if (s is null) return new MediaState(false, null, null, null, false, false, false);
        try
        {
            var props = await s.TryGetMediaPropertiesAsync();
            var info = s.GetPlaybackInfo();
            return new MediaState(
                true,
                Blank(props?.Title),
                Blank(props?.Artist),
                AppName(s.SourceAppUserModelId),
                info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                info.Controls.IsNextEnabled,
                info.Controls.IsPreviousEnabled);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            return new MediaState(false, null, null, null, false, false, false);
        }
    }

    public async Task<bool> PlayPauseAsync()
    {
        GlobalSystemMediaTransportControlsSession? s;
        lock (_gate) s = _session;
        return s is not null && await s.TryTogglePlayPauseAsync();
    }

    public async Task<bool> NextAsync()
    {
        GlobalSystemMediaTransportControlsSession? s;
        lock (_gate) s = _session;
        return s is not null && await s.TrySkipNextAsync();
    }

    public async Task<bool> PreviousAsync()
    {
        GlobalSystemMediaTransportControlsSession? s;
        lock (_gate) s = _session;
        return s is not null && await s.TrySkipPreviousAsync();
    }

    /// <summary>"Spotify.exe" → "Spotify"; "Microsoft.ZuneMusic_8wekyb3d8bbwe!Microsoft.ZuneMusic" → "ZuneMusic".</summary>
    internal static string? AppName(string? aumid)
    {
        if (string.IsNullOrWhiteSpace(aumid)) return null;
        var s = aumid;
        var bang = s.LastIndexOf('!');
        if (bang >= 0) s = s[(bang + 1)..];
        if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) s = s[..^4];
        var dot = s.LastIndexOf('.');
        if (dot >= 0 && dot < s.Length - 1) s = s[(dot + 1)..];
        return s.Length == 0 ? null : s;
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    public void Dispose()
    {
        lock (_gate)
        {
            if (_manager is not null && _currentChanged is not null)
            {
                _manager.CurrentSessionChanged -= _currentChanged;
                _currentChanged = null;
            }
            if (_session is not null)
            {
                _session.MediaPropertiesChanged -= OnSessionChanged;
                _session.PlaybackInfoChanged -= OnSessionChanged;
                _session = null;
            }
        }
    }
}
