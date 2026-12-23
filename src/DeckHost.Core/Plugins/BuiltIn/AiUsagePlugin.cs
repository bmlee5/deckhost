using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using DeckHost.Core.Config;

namespace DeckHost.Core.Plugins.BuiltIn;

public sealed record QuotaBucket(string Id, string Label, string Group, double UsedPct, long ResetsAtMs, int WindowSec);

public interface IAgyQuotaRunner
{
    bool IsAvailable { get; }
    Task<string?> RunUsageJsonAsync(CancellationToken ct);
}

/// <summary>Runs the official Antigravity CLI (`agy usage --json`) with no shell and a hard timeout.</summary>
public sealed class AgyCliRunner(Func<string?> overridePath) : IAgyQuotaRunner
{
    public bool IsAvailable => LocateAgy(overridePath()) is not null;

    public static string? LocateAgy(string? overridePath)
    {
        if (!string.IsNullOrWhiteSpace(overridePath)) return File.Exists(overridePath) ? overridePath : null;
        var pathEnv = string.Join(Path.PathSeparator,
            Environment.GetEnvironmentVariable("PATH"),
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User),
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine));
        foreach (var dir in pathEnv.Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            try
            {
                var candidate = Path.Combine(dir.Trim(), "agy.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException) { }
        }
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin", "agy.exe");
        return File.Exists(local) ? local : null;
    }

    public async Task<string?> RunUsageJsonAsync(CancellationToken ct)
    {
        var exe = LocateAgy(overridePath());
        if (exe is null) return null;
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("usage");
            psi.ArgumentList.Add("--json");
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var stdout = await proc.StandardOutput.ReadToEndAsync(timeout.Token);
            await proc.WaitForExitAsync(timeout.Token);
            return proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(stdout) ? stdout : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or OperationCanceledException or IOException)
        {
            return null;
        }
    }
}

/// <summary>
/// Dual-provider AI quota monitor:
/// - Claude: local Claude Code `.jsonl` session stats (never prompt text!) + optional `claude-limits.json` written by
///   the bundled `claude-statusline.mjs` bridge.
/// - Gemini / Antigravity: official `agy usage --json` CLI output polled every 3 minutes.
/// Also watches `agent-alert.json` for optional Claude Code Stop/Notification banners.
/// </summary>
public sealed class AiUsagePlugin : DeckPluginBase
{
    private const int ActiveSeconds = 30;
    private const int MaxAlertTitleLen = 48;
    private static readonly TimeSpan AgyPollInterval = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan AgyForceCooldown = TimeSpan.FromSeconds(15);

    private readonly string _projectsDir;
    private readonly string _alertFile;
    private readonly string _claudeLimitsFile;
    private readonly Func<AiSettings> _settings;
    private readonly IAgyQuotaRunner? _agy;
    private readonly TimeSpan _interval;
    private readonly object _gate = new();
    private readonly Dictionary<string, CachedFile> _cache = new(StringComparer.OrdinalIgnoreCase);

    private ITimer? _timer;
    private DateTime _lastAlertWriteUtc = DateTime.MinValue;
    private DateTime _lastLimitsWriteUtc = DateTime.MinValue;
    private int _alertSeq;
    private string? _alertText;
    private string? _alertKind;

    private ClaudeLimitsSnapshot? _claudeLimits;
    private GeminiSnapshot _gemini = new("not_installed", null, null, null, []);
    private DateTimeOffset _nextAgyPollAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastAgyAttemptAt = DateTimeOffset.MinValue;
    private int _agyBusy;

    private sealed record UsageItem(string MessageId, string SessionId, DateTimeOffset Timestamp, long Input, long CacheCreate, long CacheRead, long Output, string? Model)
    {
        public long Fresh => Input + Output;
        public long Total => Input + CacheCreate + CacheRead + Output;
    }

    private sealed record CachedFile(DateTime LastWriteUtc, long Length, Dictionary<string, UsageItem> Items);
    internal sealed record ClaudeLimitsSnapshot(string? Plan, long UpdatedAtMs, string? Model, long? ContextUsed, long? ContextMax, IReadOnlyList<QuotaBucket> Buckets);
    internal sealed record GeminiSnapshot(string Status, string? Plan, long? UpdatedAtMs, double? Credits, IReadOnlyList<QuotaBucket> Buckets);

    public AiUsagePlugin(
        string? claudeProjectsDir = null,
        string? alertFilePath = null,
        TimeSpan? interval = null,
        string? claudeLimitsFile = null,
        Func<AiSettings>? settings = null,
        IAgyQuotaRunner? agy = null)
    {
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _projectsDir = claudeProjectsDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects");
        _alertFile = alertFilePath ?? Path.Combine(localApp, "DeckHost", "agent-alert.json");
        _claudeLimitsFile = claudeLimitsFile ?? Path.Combine(localApp, "DeckHost", "claude-limits.json");
        _settings = settings ?? (() => new AiSettings());
        _agy = agy;
        _interval = interval ?? TimeSpan.FromSeconds(5);
    }

    public override PluginManifest Manifest { get; } = new("ai", "AI Usage");
    public override IReadOnlyList<string> StateTopics { get; } = ["ai"];

    public override IReadOnlyList<DeckActionInfo> Actions { get; } =
        [new("ai.status", "AI Usage", Idempotent: true, AllowedWhenLocked: true)];

    protected override void OnInitialize()
    {
        try { if (File.Exists(_alertFile)) _lastAlertWriteUtc = File.GetLastWriteTimeUtc(_alertFile); }
        catch (IOException) { }
        Scan();
        _ = PollGeminiAsync(force: false);
        _timer = Context.Time.CreateTimer(_ =>
        {
            Scan();
            _ = PollGeminiAsync(force: false);
        }, null, _interval, _interval);
    }

    public void RefreshSettings()
    {
        Scan();
        _ = PollGeminiAsync(force: true);
    }

    public override async Task<ActionResult> ExecuteAsync(string actionId, JsonElement? args, CancellationToken ct)
    {
        if (actionId != "ai.status") return ActionResult.Fail(ResultCodes.UnknownAction);
        Scan();
        await PollGeminiAsync(force: true, ct);
        return ActionResult.Success();
    }

    internal async Task PollGeminiAsync(bool force, CancellationToken ct = default)
    {
        if (_agy is null || !_agy.IsAvailable)
        {
            lock (_gate)
            {
                if (_gemini.Status != "not_installed")
                {
                    _gemini = new("not_installed", null, null, null, []);
                    PublishState(forcePublish: false);
                }
            }
            return;
        }

        var now = Context.Time.GetUtcNow();
        if (!force && now < _nextAgyPollAt) return;
        if (force && now - _lastAgyAttemptAt < AgyForceCooldown) return;
        if (Interlocked.Exchange(ref _agyBusy, 1) == 1) return;
        try
        {
            _lastAgyAttemptAt = now;
            var raw = await _agy.RunUsageJsonAsync(ct);
            var parsed = raw is null ? null : ParseAgyUsageJson(raw, now.ToUnixTimeMilliseconds());
            lock (_gate)
            {
                if (parsed is not null)
                {
                    _gemini = parsed;
                    _nextAgyPollAt = now + AgyPollInterval;
                }
                else
                {
                    _gemini = _gemini with { Status = _gemini.Buckets.Count > 0 ? "ok" : "error" };
                    _nextAgyPollAt = now + TimeSpan.FromMinutes(1);
                }
                PublishState(forcePublish: true);
            }
        }
        finally
        {
            Volatile.Write(ref _agyBusy, 0);
        }
    }

    internal void Scan()
    {
        lock (_gate)
        {
            var alertChanged = CheckAlertFile();
            CheckClaudeLimitsFile();
            PublishState(forcePublish: alertChanged);
        }
    }

    private void PublishState(bool forcePublish)
    {
        var now = Context.Time.GetUtcNow();
        var usage = AggregateUsage(now);
        var cfg = _settings();
        var limits = _claudeLimits;
        var hasLimits = limits is { Buckets.Count: > 0 };
        var claudePlan = !string.IsNullOrWhiteSpace(limits?.Plan) ? limits!.Plan : Blank(cfg.ClaudePlan);
        var geminiPlan = !string.IsNullOrWhiteSpace(_gemini.Plan) ? _gemini.Plan : Blank(cfg.GeminiPlan);
        var claudeModel = limits?.Model is not null ? FormatModel(limits.Model) ?? limits.Model : usage.Model;

        var state = new
        {
            available = usage.Available || hasLimits,
            todayTokens = usage.TodayTotal,
            window5hTokens = usage.Window5hTotal,
            fresh5hTokens = usage.Window5hFresh,
            cacheHitPct = usage.CacheHitPct,
            model = claudeModel,
            active = usage.Active,
            alertSeq = _alertSeq,
            alertText = _alertText,
            alertKind = _alertKind,
            claude = new
            {
                available = usage.Available || hasLimits,
                plan = claudePlan,
                updatedAtMs = limits?.UpdatedAtMs ?? (usage.LatestTsMs > 0 ? usage.LatestTsMs : (long?)null),
                hasLimits,
                buckets = limits?.Buckets ?? [],
                session = new
                {
                    model = claudeModel,
                    inputTokens = usage.SessionInput,
                    outputTokens = usage.SessionOutput,
                    cacheReadTokens = usage.SessionCacheRead,
                    cacheCreateTokens = usage.SessionCacheCreate,
                    contextUsed = limits?.ContextUsed,
                    contextMax = limits?.ContextMax,
                },
            },
            gemini = new
            {
                available = _gemini.Buckets.Count > 0,
                status = _gemini.Status,
                plan = geminiPlan,
                updatedAtMs = _gemini.UpdatedAtMs,
                credits = _gemini.Credits,
                buckets = _gemini.Buckets,
            },
        };

        if (forcePublish) Publish("ai", state);
        else PublishIfChanged("ai", state);
    }

    private void CheckClaudeLimitsFile()
    {
        try
        {
            if (!File.Exists(_claudeLimitsFile)) return;
            var writeUtc = File.GetLastWriteTimeUtc(_claudeLimitsFile);
            if (writeUtc <= _lastLimitsWriteUtc) return;
            _lastLimitsWriteUtc = writeUtc;
            var json = File.ReadAllText(_claudeLimitsFile);
            var parsed = ParseClaudeLimitsJson(json, new DateTimeOffset(writeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds());
            if (parsed is not null) _claudeLimits = parsed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }

    internal static ClaudeLimitsSnapshot? ParseClaudeLimitsJson(string json, long fallbackUpdatedMs)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var updatedAt = GetLong(root, "updatedAt");
            if (updatedAt <= 0) updatedAt = fallbackUpdatedMs;
            var plan = GetString(root, "plan");
            string? model = null;
            if (root.TryGetProperty("model", out var mp))
            {
                if (mp.ValueKind == JsonValueKind.String) model = mp.GetString();
                else if (mp.ValueKind == JsonValueKind.Object) model = GetString(mp, "display_name") ?? GetString(mp, "id");
            }

            long? ctxUsed = null, ctxMax = null;
            if (root.TryGetProperty("context_window", out var cw) && cw.ValueKind == JsonValueKind.Object)
            {
                var max = GetLong(cw, "context_window_size");
                if (max > 0) ctxMax = max;
                var usedPct = GetDouble(cw, "used_percentage");
                if (usedPct is not null && max > 0) ctxUsed = (long)Math.Round(max * usedPct.Value / 100.0);
                else
                {
                    var totalIn = GetLong(cw, "total_input_tokens");
                    if (totalIn > 0) ctxUsed = totalIn;
                }
            }

            var buckets = new List<QuotaBucket>();
            if (root.TryGetProperty("rate_limits", out var rl) && rl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in rl.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                    var usedPct = ExtractUsedPct(prop.Value);
                    if (usedPct is null) continue;
                    var resetsAt = ExtractTimestampMs(prop.Value, "resets_at", "reset_time", "resetsAt");
                    var (label, windowSec) = DescribeClaudeBucket(prop.Name);
                    buckets.Add(new QuotaBucket(prop.Name, label, "claude", Math.Clamp(Math.Round(usedPct.Value, 1), 0, 100), resetsAt, windowSec));
                }
            }

            var ordered = buckets
                .OrderBy(b => b.Id == "five_hour" ? 0 : b.Id == "seven_day" ? 1 : b.WindowSec <= 18000 ? 2 : 3)
                .ThenBy(b => b.Label, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new ClaudeLimitsSnapshot(Blank(plan), updatedAt, Blank(model), ctxUsed, ctxMax, ordered);
        }
        catch (JsonException) { return null; }
    }

    private static (string Label, int WindowSec) DescribeClaudeBucket(string id)
    {
        if (string.Equals(id, "five_hour", StringComparison.OrdinalIgnoreCase)) return ("5-hour session", 18000);
        if (string.Equals(id, "seven_day", StringComparison.OrdinalIgnoreCase)) return ("Weekly", 604800);
        if (id.StartsWith("seven_day_", StringComparison.OrdinalIgnoreCase))
            return ("Weekly \u00B7 " + TitleCase(id[10..]), 604800);
        if (id.StartsWith("five_hour_", StringComparison.OrdinalIgnoreCase))
            return ("5-hour \u00B7 " + TitleCase(id[10..]), 18000);
        var is5h = id.Contains("5h", StringComparison.OrdinalIgnoreCase) || id.Contains("five", StringComparison.OrdinalIgnoreCase) || id.Contains("session", StringComparison.OrdinalIgnoreCase);
        return (TitleCase(id), is5h ? 18000 : 604800);
    }

    internal static GeminiSnapshot? ParseAgyUsageJson(string json, long nowMs)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var data = root;
            if (root.TryGetProperty("command", out var cmd) && cmd.ValueKind == JsonValueKind.Object
                && cmd.TryGetProperty("data", out var inner) && inner.ValueKind == JsonValueKind.Object)
                data = inner;
            else if (root.TryGetProperty("data", out var topData) && topData.ValueKind == JsonValueKind.Object)
                data = topData;

            var plan = GetString(data, "plan") ?? GetString(data, "tier") ?? GetString(root, "plan");
            double? credits = GetDouble(data, "credits") ?? GetDouble(data, "remaining_credits");
            var buckets = new List<QuotaBucket>();

            if (data.TryGetProperty("groups", out var groups) && groups.ValueKind == JsonValueKind.Array)
            {
                foreach (var g in groups.EnumerateArray())
                {
                    if (g.ValueKind != JsonValueKind.Object) continue;
                    var groupName = GetString(g, "name") ?? GetString(g, "label") ?? GetString(g, "id") ?? "Gemini";
                    var groupKey = groupName.Contains("claude", StringComparison.OrdinalIgnoreCase) || groupName.Contains("gpt", StringComparison.OrdinalIgnoreCase)
                        ? "third_party"
                        : "gemini";
                    if (g.TryGetProperty("buckets", out var gb) && gb.ValueKind == JsonValueKind.Array)
                        AddAgyBuckets(buckets, gb, groupName, groupKey);
                }
            }
            else if (data.TryGetProperty("buckets", out var direct) && direct.ValueKind == JsonValueKind.Array)
            {
                AddAgyBuckets(buckets, direct, "Gemini", "gemini");
            }

            return new GeminiSnapshot("ok", Blank(plan), nowMs, credits, buckets);
        }
        catch (JsonException) { return null; }
    }

    private static void AddAgyBuckets(List<QuotaBucket> target, JsonElement arr, string groupName, string groupKey)
    {
        foreach (var b in arr.EnumerateArray())
        {
            if (b.ValueKind != JsonValueKind.Object) continue;
            var id = GetString(b, "id") ?? GetString(b, "name") ?? "quota";
            var usedPct = ExtractUsedPct(b);
            if (usedPct is null) continue;
            var resetsAt = ExtractTimestampMs(b, "reset_time", "resets_at", "resetTime", "resetsAt");
            var rawWin = GetInt(b, "window_seconds") ?? GetInt(b, "windowSeconds");
            var is5h = rawWin is > 0 and <= 36000
                || id.Contains("5h", StringComparison.OrdinalIgnoreCase)
                || id.Contains("five", StringComparison.OrdinalIgnoreCase)
                || id.Contains("hour", StringComparison.OrdinalIgnoreCase)
                || id.Contains("session", StringComparison.OrdinalIgnoreCase);
            var windowSec = rawWin is > 0 ? rawWin.Value : (is5h ? 18000 : 604800);
            var shortGroup = groupKey == "third_party" ? "Claude/GPT" : "Gemini";
            var label = (is5h ? "5-hour" : "Weekly") + " \u00B7 " + shortGroup;
            target.Add(new QuotaBucket($"{groupKey}:{id}", label, groupKey, Math.Clamp(Math.Round(usedPct.Value, 1), 0, 100), resetsAt, windowSec));
        }
    }

    private static double? ExtractUsedPct(JsonElement obj)
    {
        if (GetDouble(obj, "used_percentage") is { } up) return up;
        if (GetDouble(obj, "usedPct") is { } up2) return up2;
        if (GetDouble(obj, "remaining_fraction") is { } rf) return (1.0 - Math.Clamp(rf, 0, 1)) * 100.0;
        if (GetDouble(obj, "remainingFraction") is { } rf2) return (1.0 - Math.Clamp(rf2, 0, 1)) * 100.0;
        if (GetDouble(obj, "remaining_percentage") is { } rp) return 100.0 - Math.Clamp(rp, 0, 100);
        return null;
    }

    private static long ExtractTimestampMs(JsonElement obj, params string[] names)
    {
        foreach (var n in names)
        {
            if (!obj.TryGetProperty(n, out var p)) continue;
            if (p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out var num))
                return num > 1_000_000_000_000L ? num : num * 1000L;
            if (p.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(p.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
                return dto.ToUnixTimeMilliseconds();
        }
        return 0;
    }

    private bool CheckAlertFile()
    {
        try
        {
            if (!File.Exists(_alertFile)) return false;
            var writeUtc = File.GetLastWriteTimeUtc(_alertFile);
            if (writeUtc <= _lastAlertWriteUtc) return false;
            _lastAlertWriteUtc = writeUtc;

            var json = File.ReadAllText(_alertFile);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;

            var kind = string.Equals(GetString(root, "kind"), "attention", StringComparison.OrdinalIgnoreCase) ? "attention" : "done";
            var title = GetString(root, "title")?.Trim();
            if (string.IsNullOrEmpty(title)) title = kind == "attention" ? "Claude needs attention" : "Claude finished";
            if (title.Length > MaxAlertTitleLen) title = title[..MaxAlertTitleLen];

            _alertKind = kind;
            _alertText = title;
            _alertSeq++;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    private sealed record AggregatedUsage(
        bool Available, long TodayTotal, long Window5hTotal, long Window5hFresh, int CacheHitPct,
        string? Model, bool Active, long LatestTsMs,
        long SessionInput, long SessionOutput, long SessionCacheRead, long SessionCacheCreate);

    private AggregatedUsage AggregateUsage(DateTimeOffset now)
    {
        if (!Directory.Exists(_projectsDir))
            return new AggregatedUsage(false, 0, 0, 0, 0, null, false, 0, 0, 0, 0, 0);

        var cutoff = now.UtcDateTime.AddHours(-26);
        var activeCutoff = now.UtcDateTime.AddSeconds(-ActiveSeconds);
        var localNow = TimeZoneInfo.ConvertTime(now, TimeZoneInfo.Local);
        var localMidnight = new DateTimeOffset(localNow.Date, localNow.Offset);
        var window5hStart = now.AddHours(-5);

        var livePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var active = false;

        try
        {
            foreach (var path in Directory.EnumerateFiles(_projectsDir, "*.jsonl", SearchOption.AllDirectories))
            {
                FileInfo info;
                try { info = new FileInfo(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                if (info.LastWriteTimeUtc < cutoff) continue;
                livePaths.Add(path);
                if (info.LastWriteTimeUtc >= activeCutoff) active = true;

                if (!_cache.TryGetValue(path, out var cached)
                    || cached.LastWriteUtc != info.LastWriteTimeUtc
                    || cached.Length != info.Length)
                {
                    _cache[path] = new CachedFile(info.LastWriteTimeUtc, info.Length, ParseFile(path));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new AggregatedUsage(false, 0, 0, 0, 0, null, false, 0, 0, 0, 0, 0);
        }

        foreach (var stale in _cache.Keys.Where(k => !livePaths.Contains(k)).ToList())
            _cache.Remove(stale);

        var deduped = new Dictionary<string, UsageItem>(StringComparer.Ordinal);
        foreach (var file in _cache.Values)
            foreach (var (id, item) in file.Items)
                if (!deduped.TryGetValue(id, out var existing) || item.Total > existing.Total)
                    deduped[id] = item;

        long today = 0, w5h = 0, w5hFresh = 0, cacheReadSum = 0, totalInputSum = 0;
        UsageItem? latest = null;
        foreach (var item in deduped.Values)
        {
            if (item.Timestamp >= localMidnight) today += item.Total;
            if (item.Timestamp >= window5hStart)
            {
                w5h += item.Total;
                w5hFresh += item.Fresh;
                cacheReadSum += item.CacheRead;
                totalInputSum += item.Input + item.CacheCreate + item.CacheRead;
            }
            if (latest is null || item.Timestamp > latest.Timestamp) latest = item;
        }

        long sIn = 0, sOut = 0, sCr = 0, sCc = 0;
        if (latest is not null)
        {
            foreach (var item in deduped.Values.Where(x => x.SessionId == latest.SessionId))
            {
                sIn += item.Input;
                sOut += item.Output;
                sCr += item.CacheRead;
                sCc += item.CacheCreate;
            }
        }

        var cacheHitPct = totalInputSum > 0 ? (int)Math.Round(cacheReadSum * 100.0 / totalInputSum) : 0;
        return new AggregatedUsage(true, today, w5h, w5hFresh, cacheHitPct, FormatModel(latest?.Model), active,
            latest?.Timestamp.ToUnixTimeMilliseconds() ?? 0, sIn, sOut, sCr, sCc);
    }

    private static Dictionary<string, UsageItem> ParseFile(string path)
    {
        var items = new Dictionary<string, UsageItem>(StringComparer.Ordinal);
        var sessionId = Path.GetFileNameWithoutExtension(path);
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs);
            string? line;
            var lineNo = 0;
            while ((line = reader.ReadLine()) is not null)
            {
                lineNo++;
                if (!line.Contains("\"usage\"", StringComparison.Ordinal)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) continue;
                    if (GetString(root, "type") != "assistant") continue;
                    if (!DateTimeOffset.TryParse(GetString(root, "timestamp"), out var ts)) continue;
                    if (!root.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object) continue;
                    if (!msg.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object) continue;

                    var id = GetString(msg, "id") ?? $"{path}:{lineNo}";
                    var item = new UsageItem(
                        id,
                        sessionId,
                        ts,
                        GetLong(usage, "input_tokens"),
                        GetLong(usage, "cache_creation_input_tokens"),
                        GetLong(usage, "cache_read_input_tokens"),
                        GetLong(usage, "output_tokens"),
                        GetString(msg, "model"));

                    if (!items.TryGetValue(id, out var existing) || item.Total > existing.Total)
                        items[id] = item;
                }
                catch (JsonException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return items;
    }

    private static string? GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static long GetLong(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out var v) && v > 0 ? v : 0;

    private static int? GetInt(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var v) ? v : null;

    private static double? GetDouble(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out var v) && double.IsFinite(v) ? v : null;

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static string TitleCase(string s) =>
        string.Join(' ', s.Split(['_', '-'], StringSplitOptions.RemoveEmptyEntries)
            .Select(w => char.ToUpperInvariant(w[0]) + w[1..].ToLowerInvariant()));

    internal static string? FormatModel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return null;
        var s = model.Trim().ToLowerInvariant();
        if (s.StartsWith("claude-", StringComparison.Ordinal)) s = s[7..];
        var parts = s.Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        var family = char.ToUpperInvariant(parts[0][0]) + parts[0][1..];
        if (parts.Length >= 3 && int.TryParse(parts[1], out var maj) && int.TryParse(parts[2], out var min) && min < 100)
            return $"{family} {maj}.{min}";
        if (parts.Length >= 2 && int.TryParse(parts[1], out var single))
            return $"{family} {single}";
        return family;
    }

    public override void Dispose() => _timer?.Dispose();
}
