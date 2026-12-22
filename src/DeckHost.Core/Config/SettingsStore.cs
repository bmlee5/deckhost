using DeckHost.Core.Plugins.BuiltIn;

namespace DeckHost.Core.Config;

public sealed record HostSettings
{
    public WeatherLocation Weather { get; init; } = WeatherLocation.Default;
    public PomodoroSettings Pomodoro { get; init; } = new();

    /// <summary>Explicit adb.exe path chosen in the Tray; null = auto-detect.</summary>
    public string? AdbPathOverride { get; init; }

    /// <summary>Serial of the tablet to use when several devices are attached.</summary>
    public string? PinnedSerial { get; init; }
}

public sealed class SettingsStore
{
    private readonly string _path;
    private readonly object _gate = new();
    private HostSettings _current;

    public SettingsStore(string path)
    {
        _path = path;
        _current = JsonFile.Read<HostSettings>(path) ?? new HostSettings();
    }

    public HostSettings Current { get { lock (_gate) return _current; } }

    public void Update(Func<HostSettings, HostSettings> change)
    {
        lock (_gate)
        {
            _current = change(_current);
            JsonFile.Write(_path, _current);
        }
    }
}
