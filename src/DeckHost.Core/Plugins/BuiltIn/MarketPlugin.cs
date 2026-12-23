using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DeckHost.Core.Config;
using Microsoft.Extensions.Logging;

namespace DeckHost.Core.Plugins.BuiltIn;

/// <summary>
/// Read-only Market Watchlist via Yahoo Finance public v8 chart endpoint (no API key).
/// 5-minute cache, 2-minute failure retry, 5s forced-refresh guard, max 6 sanitized symbols.
/// </summary>
public sealed partial class MarketPlugin(HttpClient http, Func<MarketSettings> settings) : DeckPluginBase
{
    public static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan MinForcedGap = TimeSpan.FromSeconds(5);
    public const int MaxSymbols = 6;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private ITimer? _timer;
    private DateTimeOffset _nextFetchAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastAttemptAt = DateTimeOffset.MinValue;
    private bool _stale;
    private string _lastSymbolsKey = "";
    private object[] _lastQuotes = [];

    public override PluginManifest Manifest { get; } = new("market", "Markets");
    public override IReadOnlyList<string> StateTopics { get; } = ["market"];
    public override IReadOnlyList<DeckActionInfo> Actions { get; } =
        [new("market.refresh", "Markets", Idempotent: true, AllowedWhenLocked: true)];

    protected override void OnInitialize()
    {
        var cfg = settings();
        Publish("market", new { enabled = cfg.Enabled, stale = false, quotes = Array.Empty<object>() });
        _timer = Context.Time.CreateTimer(_ => _ = RefreshAsync(force: false), null, TimeSpan.Zero, TimeSpan.FromMinutes(1));
    }

    public override async Task<ActionResult> ExecuteAsync(string actionId, JsonElement? args, CancellationToken ct)
    {
        if (actionId != "market.refresh") return ActionResult.Fail(ResultCodes.UnknownAction);
        return await RefreshAsync(force: true, ct) ? ActionResult.Success() : ActionResult.Fail(ResultCodes.Error);
    }

    public static IReadOnlyList<string> SanitizeSymbols(IEnumerable<string>? raw)
    {
        if (raw is null) return [];
        var list = new List<string>(MaxSymbols);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in raw)
        {
            var s = item.Trim().ToUpperInvariant();
            if (s.Length == 0 || !SymbolRegex().IsMatch(s)) continue;
            if (seen.Add(s)) list.Add(s);
            if (list.Count >= MaxSymbols) break;
        }
        return list;
    }

    public async Task<bool> RefreshAsync(bool force, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var cfg = settings();
            if (!cfg.Enabled)
            {
                _lastQuotes = [];
                _lastSymbolsKey = "";
                _stale = false;
                PublishIfChanged("market", new { enabled = false, stale = false, quotes = Array.Empty<object>() });
                return true;
            }

            var symbols = SanitizeSymbols(cfg.EffectiveSymbols);
            if (symbols.Count == 0)
            {
                _lastQuotes = [];
                PublishIfChanged("market", new { enabled = true, stale = false, quotes = Array.Empty<object>() });
                return true;
            }

            var key = string.Join(',', symbols);
            var changed = !string.Equals(key, _lastSymbolsKey, StringComparison.Ordinal);
            var now = Context.Time.GetUtcNow();
            if (!force && !changed && now < _nextFetchAt) return !_stale;
            if (force && !changed && now - _lastAttemptAt < MinForcedGap) return !_stale;
            _lastAttemptAt = now;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));

            var fetched = await Task.WhenAll(symbols.Select(sym => FetchQuoteSafeAsync(sym, timeout.Token)));
            var results = new List<object>(symbols.Count);
            foreach (var quote in fetched)
            {
                if (quote is not null) results.Add(quote);
            }
            var anyOk = results.Count > 0;

            _lastSymbolsKey = key;
            if (anyOk)
            {
                _lastQuotes = [.. results];
                _stale = results.Count < symbols.Count;
                _nextFetchAt = now + CacheFor;
                Publish("market", new { enabled = true, stale = _stale, quotes = _lastQuotes });
                return true;
            }

            _stale = true;
            _nextFetchAt = now + RetryAfterFailure;
            if (changed) _lastQuotes = [];
            Publish("market", new { enabled = true, stale = true, quotes = _lastQuotes });
            return false;
        }
        finally { _gate.Release(); }
    }

    private async Task<object?> FetchQuoteSafeAsync(string symbol, CancellationToken ct)
    {
        try
        {
            return await FetchQuoteAsync(symbol, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException or NotSupportedException)
        {
            Context.CreateLogger("DeckHost.Market").LogWarning("Quote fetch failed for {Symbol}: {Message}", symbol, ex.Message);
            return null;
        }
    }

    private async Task<object?> FetchQuoteAsync(string symbol, CancellationToken ct)
    {
        var url = $"https://query1.finance.yahoo.com/v8/finance/chart/{Uri.EscapeDataString(symbol)}?interval=1d&range=1d";
        using var resp = await http.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"HTTP {(int)resp.StatusCode}");
        var data = await resp.Content.ReadFromJsonAsync<YahooChartResponse>(cancellationToken: ct);
        var meta = data?.Chart?.Result?.FirstOrDefault()?.Meta;
        if (meta?.RegularMarketPrice is not { } price || price <= 0) return null;

        double? changePct;
        if (meta.RegularMarketChangePercent is { } marketPct && double.IsFinite(marketPct))
        {
            changePct = Math.Round(marketPct, 2);
        }
        else
        {
            var prev = meta.ChartPreviousClose ?? meta.PreviousClose;
            changePct = prev is > 0 ? Math.Round((price - prev.Value) * 100.0 / prev.Value, 2) : null;
        }
        return new { symbol, price = Math.Round(price, 2), changePct };
    }

    public override void Dispose() => _timer?.Dispose();

    [GeneratedRegex(@"^[A-Z0-9.\^=-]{1,12}$")]
    private static partial Regex SymbolRegex();

    private sealed record YahooChartResponse([property: JsonPropertyName("chart")] YahooChart? Chart);
    private sealed record YahooChart([property: JsonPropertyName("result")] YahooResult[]? Result);
    private sealed record YahooResult([property: JsonPropertyName("meta")] YahooMeta? Meta);
    private sealed record YahooMeta(
        [property: JsonPropertyName("regularMarketPrice")] double? RegularMarketPrice,
        [property: JsonPropertyName("regularMarketChangePercent")] double? RegularMarketChangePercent,
        [property: JsonPropertyName("chartPreviousClose")] double? ChartPreviousClose,
        [property: JsonPropertyName("previousClose")] double? PreviousClose);
}
