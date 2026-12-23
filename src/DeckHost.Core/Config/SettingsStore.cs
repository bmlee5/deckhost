using DeckHost.Core.Plugins.BuiltIn;

namespace DeckHost.Core.Config;

public sealed record NightDimSettings(bool Enabled = false, int StartHour = 22, int EndHour = 7, bool DimOnLock = false);

public sealed record MarketSettings(bool Enabled = true, IReadOnlyList<string>? Symbols = null)
{
    public static readonly IReadOnlyList<string> DefaultSymbols = ["SPY", "QQQ", "NVDA", "BTC-USD"];
    public IReadOnlyList<string> EffectiveSymbols => Symbols is { Count: > 0 } ? Symbols : DefaultSymbols;
}

public sealed record WorldClockEntry(string Label, string TimeZoneId);

public sealed record AiSettings(string? ClaudePlan = null, string? GeminiPlan = null, string? AgyPathOverride = null);

public sealed record HostSettings
{
    public WeatherLocation Weather { get; init; } = WeatherLocation.Default;
    public PomodoroSettings Pomodoro { get; init; } = new();
    public NightDimSettings NightDim { get; init; } = new();
    public MarketSettings Market { get; init; } = new();
    public AiSettings Ai { get; init; } = new();
    public IReadOnlyList<WorldClockEntry> WorldClocks { get; init; } =
    [
        new("NYC", "Eastern Standard Time"),
        new("UTC", "UTC"),
    ];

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
