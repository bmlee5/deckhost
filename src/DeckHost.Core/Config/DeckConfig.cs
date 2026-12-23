using System.Text.Json;
using Json.Schema;

namespace DeckHost.Core.Config;

public sealed record DeckTile(int Slot, string Label, string Action, string? Icon = null, string? Color = null, string? Target = null);
public sealed record DeckProfile(string Id, string Name, IReadOnlyList<DeckTile> Tiles);
/// <summary>
/// Foreground → profile rule. <see cref="Exe"/> matches the exe name; <see cref="Title"/> matches text inside the
/// window title (case-insensitive, any dash matches any dash). At least one is set; both must match when both are.
/// </summary>
public sealed record AppProfileMapping(string? Exe, string Profile, string? Title = null)
{
    public string Describe() => Title is null ? $"'{Exe}'" : Exe is null ? $"title '{Title}'" : $"'{Exe}' + title '{Title}'";
}

public sealed record DeckConfig(
    int Version,
    string DefaultProfile,
    IReadOnlyList<DeckProfile> Profiles,
    IReadOnlyList<AppProfileMapping>? AppProfiles)
{
    public static DeckConfig Empty { get; } = new(1, "default", [new DeckProfile("default", "Default", [])], []);
}

public sealed record DeckLoadResult(DeckConfig? Config, IReadOnlyList<string> Errors)
{
    public bool Ok => Config is not null;
}

/// <summary>
/// Validates deck.json (SPEC §2): JSON Schema shape first, then cross-references —
/// tiles may only reference allowlist IDs or built-in action IDs.
/// </summary>
public static class DeckConfigLoader
{
    private static readonly Lazy<JsonSchema> Schema = new(() =>
    {
        using var s = typeof(DeckConfigLoader).Assembly.GetManifestResourceStream("DeckHost.deck.schema.json")
            ?? throw new InvalidOperationException("deck.schema.json resource missing");
        using var reader = new StreamReader(s);
        return JsonSchema.FromText(reader.ReadToEnd());
    });

    // Hand-edited files may carry comments and trailing commas; the element's raw text still holds them.
    private static readonly JsonSerializerOptions ReadOptions = new(JsonFile.Options)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static DeckLoadResult Load(string json, IReadOnlySet<string> knownActionIds)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        }
        catch (JsonException ex)
        {
            return Fail($"deck.json is not valid JSON (line {ex.LineNumber + 1}): {ex.Message}");
        }

        using (doc)
        {
            var eval = Schema.Value.Evaluate(doc.RootElement, new EvaluationOptions { OutputFormat = OutputFormat.List });
            if (!eval.IsValid)
            {
                var schemaErrors = (eval.Details ?? [])
                    .Where(d => d.Errors is { Count: > 0 })
                    .SelectMany(d => d.Errors!.Select(e => $"{Location(d.InstanceLocation.ToString())}: {e.Value}"))
                    .Distinct()
                    .Take(20)
                    .ToList();
                return new DeckLoadResult(null, schemaErrors.Count > 0 ? schemaErrors : ["deck.json does not match the schema."]);
            }

            var config = doc.RootElement.Deserialize<DeckConfig>(ReadOptions)!;
            var errors = CrossCheck(config, knownActionIds);
            return errors.Count == 0 ? new DeckLoadResult(config, []) : new DeckLoadResult(null, errors);
        }
    }

    private static List<string> CrossCheck(DeckConfig config, IReadOnlySet<string> known)
    {
        var errors = new List<string>();
        var allProfileIds = config.Profiles.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        var profileIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in config.Profiles)
        {
            if (!profileIds.Add(p.Id)) errors.Add($"Duplicate profile id '{p.Id}'.");
            var slots = new HashSet<int>();
            foreach (var t in p.Tiles)
            {
                if (!slots.Add(t.Slot)) errors.Add($"Profile '{p.Id}': slot {t.Slot} is used twice.");
                if (!known.Contains(t.Action))
                    errors.Add($"Profile '{p.Id}' slot {t.Slot}: unknown action '{t.Action}'. Add it to the allowlist in the Tray first.");
                if (t.Target is not null && !allProfileIds.Contains(t.Target))
                    errors.Add($"Profile '{p.Id}' slot {t.Slot}: unknown target profile '{t.Target}'.");
            }
        }
        if (!profileIds.Contains(config.DefaultProfile))
            errors.Add($"defaultProfile '{config.DefaultProfile}' does not exist.");

        var rules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in config.AppProfiles ?? [])
        {
            if (!rules.Add((m.Exe ?? "*") + "|" + (m.Title ?? ""))) errors.Add($"appProfiles: {m.Describe()} is mapped twice.");
            if (!profileIds.Contains(m.Profile)) errors.Add($"appProfiles: {m.Describe()} maps to unknown profile '{m.Profile}'.");
        }
        return errors;
    }

    private static string Location(string pointer) => string.IsNullOrEmpty(pointer) ? "(root)" : pointer;

    private static DeckLoadResult Fail(string error) => new(null, [error]);
}

/// <summary>Holds the live deck config; a failed reload keeps the last good config live.</summary>
public sealed class DeckConfigService
{
    private readonly string _path;
    private readonly Func<IReadOnlySet<string>> _knownActions;
    private DeckConfig _current = DeckConfig.Empty;

    public DeckConfigService(string path, Func<IReadOnlySet<string>> knownActions)
    {
        _path = path;
        _knownActions = knownActions;
    }

    public DeckConfig Current => Volatile.Read(ref _current);
    public string FilePath => _path;
    public event Action<DeckConfig>? Reloaded;

    public void EnsureFileExists()
    {
        if (File.Exists(_path)) return;
        JsonFile.WriteText(_path, """
            {
              "version": 1,
              "defaultProfile": "default",
              "profiles": [
                { "id": "default", "name": "Default", "tiles": [] }
              ],
              "appProfiles": []
            }
            """);
    }

    public DeckLoadResult Reload()
    {
        EnsureFileExists();
        var result = DeckConfigLoader.Load(File.ReadAllText(_path), _knownActions());
        if (result.Config is { } config)
        {
            Volatile.Write(ref _current, config);
            Reloaded?.Invoke(config);
        }
        return result;
    }

    /// <summary>
    /// Layout editor save: validates exactly like a hand-edited file, keeps the previous file as deck.backup.json,
    /// writes atomically and makes the result live. Nothing is written when validation fails.
    /// </summary>
    public DeckLoadResult Save(DeckConfig config)
    {
        var text = DeckEdits.Serialize(config);
        var result = DeckConfigLoader.Load(text, _knownActions());
        if (result.Config is not { } valid) return result;
        if (File.Exists(_path)) File.Copy(_path, BackupPath, overwrite: true);
        JsonFile.WriteText(_path, text);
        Volatile.Write(ref _current, valid);
        Reloaded?.Invoke(valid);
        return result;
    }

    public string BackupPath => Path.Combine(Path.GetDirectoryName(_path) ?? ".", "deck.backup.json");
}
