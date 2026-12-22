using System.Diagnostics;
using NAudio.CoreAudioApi;

namespace DeckHost.Core.Platform;

public sealed record MicState(bool Available, bool Muted, string? Device);

public interface IMicController : IDisposable
{
    MicState Read();
    /// <summary>Idempotent: sets (not toggles) mute on every default capture endpoint.</summary>
    void SetMute(bool mute);
    /// <summary>Raised on mute/volume notifications and default-device changes (any thread).</summary>
    event Action? Changed;
}

/// <summary>ExePath is for icons only (null for master/system or unreadable processes); never sent to the tablet.</summary>
public sealed record MixerEntry(string Key, string Name, float Volume, bool Muted, string? ExePath = null);

public interface IMixerController : IDisposable
{
    /// <summary>"master" first, then one entry per app (sessions grouped by process).</summary>
    IReadOnlyList<MixerEntry> Read();
    bool SetVolume(string key, float volume);
    bool SetMute(string key, bool muted);
}

/// <summary>
/// Global mic mute over the default eConsole and eCommunications capture endpoints (SPEC §3.2), with live
/// OnVolumeNotification sync and default-device hot-swap handling.
/// </summary>
public sealed class WasapiMic : IMicController
{
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly MMDeviceNotificationClient _notifications;
    private readonly object _gate = new();
    private List<MMDevice> _devices = [];

    public WasapiMic()
    {
        Bind();
        // Raised on the audio worker thread; never call back into the enumerator there, so rebind on the pool.
        _notifications = _enumerator.CreateNotificationClient(useSynchronizationContext: false);
        _notifications.DefaultDeviceChanged += (_, e) => { if (e.Flow == DataFlow.Capture) Rebind(); };
        _notifications.DeviceStateChanged += (_, _) => Rebind();
        _notifications.DeviceAdded += (_, _) => Rebind();
        _notifications.DeviceRemoved += (_, _) => Rebind();
    }

    public event Action? Changed;

    public MicState Read()
    {
        lock (_gate)
        {
            if (_devices.Count == 0) return new MicState(false, false, null);
            try
            {
                return new MicState(true, _devices.All(d => d.AudioEndpointVolume.Mute), _devices[0].FriendlyName);
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
            {
                return new MicState(false, false, null);
            }
        }
    }

    public void SetMute(bool mute)
    {
        lock (_gate)
            foreach (var d in _devices) d.AudioEndpointVolume.Mute = mute;
    }

    private void Bind()
    {
        lock (_gate)
        {
            foreach (var d in _devices)
            {
                d.AudioEndpointVolume.OnVolumeNotification -= OnVolume;
                d.Dispose();
            }
            var bound = new List<MMDevice>();
            foreach (var role in new[] { Role.Console, Role.Communications })
            {
                try
                {
                    var d = _enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, role);
                    if (bound.Any(b => b.ID == d.ID)) { d.Dispose(); continue; }
                    d.AudioEndpointVolume.OnVolumeNotification += OnVolume;
                    bound.Add(d);
                }
                catch (System.Runtime.InteropServices.COMException) { /* no capture device for this role */ }
            }
            _devices = bound;
        }
    }

    private void OnVolume(AudioVolumeNotificationData data) => Changed?.Invoke();

    private void Rebind() => Task.Run(() =>
    {
        Bind();
        Changed?.Invoke();
    });

    public void Dispose()
    {
        _notifications.Dispose();
        lock (_gate)
            foreach (var d in _devices)
            {
                d.AudioEndpointVolume.OnVolumeNotification -= OnVolume;
                d.Dispose();
            }
        _enumerator.Dispose();
    }
}

/// <summary>
/// Per-app mixer over the default render endpoint (SPEC §3.3). Sessions are grouped by process name, so
/// Chrome's many sessions show as one "Chrome" row; changes apply to the whole group.
/// </summary>
public sealed class WasapiMixer : IMixerController
{
    public const string MasterKey = "master";
    private const string SystemKey = "system";
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly Dictionary<uint, (string Key, string Name, string? Path)> _processNames = [];

    public IReadOnlyList<MixerEntry> Read()
    {
        using var device = Default();
        if (device is null) return [];
        var list = new List<MixerEntry>
        {
            new(MasterKey, "Master", device.AudioEndpointVolume.MasterVolumeLevelScalar, device.AudioEndpointVolume.Mute),
        };
        list.AddRange(Groups(device).Select(g =>
        {
            var vols = g.Value.Sessions;
            return new MixerEntry(g.Key, g.Value.Name, vols.Max(s => s.SimpleAudioVolume.Volume), vols.All(s => s.SimpleAudioVolume.Mute), g.Value.Path);
        }).OrderBy(e => e.Key == SystemKey).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase));
        return list;
    }

    public bool SetVolume(string key, float volume)
    {
        volume = Math.Clamp(volume, 0f, 1f);
        using var device = Default();
        if (device is null) return false;
        if (key == MasterKey)
        {
            device.AudioEndpointVolume.MasterVolumeLevelScalar = volume;
            return true;
        }
        if (!Groups(device).TryGetValue(key, out var g)) return false;
        foreach (var s in g.Sessions) s.SimpleAudioVolume.Volume = volume;
        return true;
    }

    public bool SetMute(string key, bool muted)
    {
        using var device = Default();
        if (device is null) return false;
        if (key == MasterKey)
        {
            device.AudioEndpointVolume.Mute = muted;
            return true;
        }
        if (!Groups(device).TryGetValue(key, out var g)) return false;
        foreach (var s in g.Sessions) s.SimpleAudioVolume.Mute = muted;
        return true;
    }

    private MMDevice? Default()
    {
        try { return _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia); }
        catch (System.Runtime.InteropServices.COMException) { return null; }
    }

    private Dictionary<string, (string Name, string? Path, List<AudioSessionControl> Sessions)> Groups(MMDevice device)
    {
        var manager = device.AudioSessionManager;
        manager.RefreshSessions();
        var sessions = manager.Sessions;
        var groups = new Dictionary<string, (string Name, string? Path, List<AudioSessionControl> Sessions)>(StringComparer.Ordinal);
        for (var i = 0; i < sessions.Count; i++)
        {
            var s = sessions[i];
            if (s.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateExpired) continue;
            var (key, name, path) = s.IsSystemSoundsSession ? (SystemKey, "System sounds", null) : Identify(s.GetProcessID);
            if (key.Length == 0) continue;
            if (!groups.TryGetValue(key, out var g)) groups[key] = g = (name, path, []);
            g.Sessions.Add(s);
        }
        return groups;
    }

    private (string Key, string Name, string? Path) Identify(uint pid)
    {
        lock (_processNames)
        {
            if (_processNames.TryGetValue(pid, out var cached)) return cached;
            (string, string, string?) result;
            try
            {
                using var p = Process.GetProcessById((int)pid);
                var key = p.ProcessName.ToLowerInvariant();
                string? name = null, path = null;
                try
                {
                    path = p.MainModule?.FileName;
                    name = p.MainModule?.FileVersionInfo.FileDescription;
                }
                catch (Exception) { } // protected or elevated process
                if (string.IsNullOrWhiteSpace(name) || name.Length > 24) name = Pretty(p.ProcessName);
                result = (key, name, path);
            }
            catch (ArgumentException) { result = ("", "", null); } // process already gone
            if (_processNames.Count > 256) _processNames.Clear();
            _processNames[pid] = result;
            return result;
        }
    }

    private static string Pretty(string processName) =>
        processName.Length == 0 ? processName : char.ToUpperInvariant(processName[0]) + processName[1..];

    public void Dispose() => _enumerator.Dispose();
}
