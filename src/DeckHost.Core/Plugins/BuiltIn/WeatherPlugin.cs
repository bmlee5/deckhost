using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace DeckHost.Core.Plugins.BuiltIn;

public sealed record WeatherLocation(string Label, double Latitude, double Longitude, bool Fahrenheit = true)
{
    /// <summary>Default: Aurora, CO 80016 (approximate ZIP centroid).</summary>
    public static WeatherLocation Default { get; } = new("Aurora, CO", 39.5965, -104.7148);
}

public sealed record GeoResult(string Name, string? Admin1, string? Country, double Latitude, double Longitude)
{
    public string Display => string.Join(", ", new[] { Name, Admin1, Country }.Where(s => !string.IsNullOrEmpty(s)));
}

/// <summary>
/// Open-Meteo weather (no API key, SPEC §3.1): 15-minute cache; on failure keep the last reading and mark it stale.
/// Only the configured coordinates leave the PC.
/// </summary>
public sealed class WeatherPlugin(HttpClient http, Func<WeatherLocation> location) : DeckPluginBase
{
    public static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(2);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private ITimer? _timer;
    private static readonly TimeSpan MinForcedGap = TimeSpan.FromSeconds(30);
    private DateTimeOffset _nextFetchAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastAttemptAt = DateTimeOffset.MinValue;
    private bool _stale;
    private object? _lastReading;
    private WeatherLocation? _lastLocation;

    public override PluginManifest Manifest { get; } = new("weather", "Weather");
    public override IReadOnlyList<string> StateTopics { get; } = ["weather"];
    public override IReadOnlyList<DeckActionInfo> Actions { get; } =
        [new("weather.refresh", "Weather", Idempotent: true, AllowedWhenLocked: true)];

    protected override void OnInitialize()
    {
        Publish("weather", new { available = false, stale = false, location = location().Label });
        _timer = Context.Time.CreateTimer(_ => _ = RefreshAsync(force: false), null, TimeSpan.Zero, TimeSpan.FromMinutes(1));
    }

    public override async Task<ActionResult> ExecuteAsync(string actionId, JsonElement? args, CancellationToken ct)
    {
        if (actionId != "weather.refresh") return ActionResult.Fail(ResultCodes.UnknownAction);
        return await RefreshAsync(force: true, ct) ? ActionResult.Success() : ActionResult.Fail(ResultCodes.Error);
    }

    /// <summary>Fetches if the cache expired, the location changed, or forced. Returns true when data is fresh.</summary>
    public async Task<bool> RefreshAsync(bool force, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var loc = location();
            var now = Context.Time.GetUtcNow();
            var changed = loc != _lastLocation;
            if (!force && !changed && now < _nextFetchAt) return !_stale;
            if (force && !changed && now - _lastAttemptAt < MinForcedGap) return !_stale; // tap spam guard
            _lastAttemptAt = now;

            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(4));
                var forecast = await http.GetFromJsonAsync<Forecast>(ForecastUrl(loc), timeout.Token)
                    ?? throw new JsonException("empty forecast");
                _lastReading = Reading(loc, forecast, now);
                _lastLocation = loc;
                _nextFetchAt = now + CacheFor;
                _stale = false;
                Publish("weather", _lastReading);
                return true;
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException or NotSupportedException)
            {
                Context.CreateLogger("DeckHost.Weather").LogWarning("Weather fetch failed: {Message}", ex.Message);
                // Next automatic attempt in ~2 minutes rather than waiting out the 15-minute cache.
                _nextFetchAt = now + RetryAfterFailure;
                _stale = true;
                if (changed)
                {
                    _lastReading = null;
                    _lastLocation = loc;
                }
                Publish("weather", _lastReading is null
                    ? new { available = false, stale = true, location = loc.Label }
                    : MarkStale(_lastReading));
                return false;
            }
        }
        finally { _gate.Release(); }
    }

    public static async Task<IReadOnlyList<GeoResult>> GeocodeAsync(HttpClient http, string query, CancellationToken ct = default)
    {
        // ZIP codes aren't searchable on Open-Meteo; search the name part ("Aurora 80016" → "Aurora").
        var name = string.Join(' ', query.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries)
            .Where(w => !w.All(char.IsDigit)));
        if (name.Length < 2) return [];
        var url = "https://geocoding-api.open-meteo.com/v1/search?count=10&language=en&format=json&name=" + Uri.EscapeDataString(name);
        var result = await http.GetFromJsonAsync<GeoResponse>(url, ct);
        return (result?.Results ?? []).Select(r => new GeoResult(r.Name, r.Admin1, r.Country, r.Latitude, r.Longitude)).ToArray();
    }

    internal static string ForecastUrl(WeatherLocation loc) =>
        FormattableString.Invariant($"https://api.open-meteo.com/v1/forecast?latitude={loc.Latitude:0.####}&longitude={loc.Longitude:0.####}") +
        "&current=temperature_2m,weather_code,is_day,wind_speed_10m,relative_humidity_2m" +
        "&daily=temperature_2m_max,temperature_2m_min&timezone=auto&forecast_days=1" +
        (loc.Fahrenheit ? "&temperature_unit=fahrenheit&wind_speed_unit=mph" : "&wind_speed_unit=kmh");

    private static object Reading(WeatherLocation loc, Forecast f, DateTimeOffset now) => new
    {
        available = true,
        stale = false,
        location = loc.Label,
        unit = loc.Fahrenheit ? "F" : "C",
        temp = Math.Round(f.Current.Temperature),
        code = f.Current.WeatherCode,
        condition = Describe(f.Current.WeatherCode),
        isDay = f.Current.IsDay == 1,
        high = f.Daily?.Max is { Length: > 0 } hi ? Math.Round(hi[0]) : (double?)null,
        low = f.Daily?.Min is { Length: > 0 } lo ? Math.Round(lo[0]) : (double?)null,
        humidity = f.Current.Humidity,
        wind = Math.Round(f.Current.Wind),
        windUnit = loc.Fahrenheit ? "mph" : "km/h",
        updatedAt = now.ToUnixTimeMilliseconds(),
    };

    private static object MarkStale(object reading)
    {
        var node = JsonSerializer.SerializeToNode(reading)!.AsObject();
        node["stale"] = true;
        return node;
    }

    /// <summary>WMO weather interpretation codes → short English labels (≤12 chars).</summary>
    public static string Describe(int code) => code switch
    {
        0 => "Clear",
        1 => "Mostly clear",
        2 => "Partly cloudy",
        3 => "Overcast",
        45 or 48 => "Fog",
        51 or 53 or 55 => "Drizzle",
        56 or 57 => "Icy drizzle",
        61 or 63 => "Rain",
        65 => "Heavy rain",
        66 or 67 => "Freezing rain",
        71 or 73 => "Snow",
        75 => "Heavy snow",
        77 => "Snow grains",
        80 or 81 or 82 => "Showers",
        85 or 86 => "Snow showers",
        95 => "Thunderstorm",
        96 or 99 => "Hail storm",
        _ => "Unknown",
    };

    public override void Dispose() => _timer?.Dispose();

    private sealed record Forecast(
        [property: JsonPropertyName("current")] CurrentBlock Current,
        [property: JsonPropertyName("daily")] DailyBlock? Daily);

    private sealed record CurrentBlock(
        [property: JsonPropertyName("temperature_2m")] double Temperature,
        [property: JsonPropertyName("weather_code")] int WeatherCode,
        [property: JsonPropertyName("is_day")] int IsDay,
        [property: JsonPropertyName("wind_speed_10m")] double Wind,
        [property: JsonPropertyName("relative_humidity_2m")] int Humidity);

    private sealed record DailyBlock(
        [property: JsonPropertyName("temperature_2m_max")] double[]? Max,
        [property: JsonPropertyName("temperature_2m_min")] double[]? Min);

    private sealed record GeoResponse([property: JsonPropertyName("results")] GeoItem[]? Results);

    private sealed record GeoItem(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("admin1")] string? Admin1,
        [property: JsonPropertyName("country")] string? Country,
        [property: JsonPropertyName("latitude")] double Latitude,
        [property: JsonPropertyName("longitude")] double Longitude);
}
