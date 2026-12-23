using System.Text;
using DeckHost.Core.Config;

namespace DeckHost.Core.Allowlist;

/// <summary>
/// The action allowlist. Mutated ONLY from the Tray UI (SPEC §2) — no server endpoint touches it.
/// Stored as plain JSON for readability/backup; entries are re-validated on load and pinned at approval.
/// </summary>
public sealed class AllowlistStore
{
    private readonly string _path;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private List<AllowlistEntry> _entries;

    public AllowlistStore(string path, TimeProvider? time = null)
    {
        _path = path;
        _time = time ?? TimeProvider.System;
        _entries = (JsonFile.Read<List<AllowlistEntry>>(path) ?? []).Where(IsStructurallyValid).ToList();
    }

    public event Action? Changed;

    public IReadOnlyList<AllowlistEntry> List()
    {
        lock (_gate) return _entries.ToArray();
    }

    public AllowlistEntry? Get(string id)
    {
        lock (_gate) return _entries.Find(e => e.Id == id);
    }

    public IReadOnlySet<string> Ids()
    {
        lock (_gate) return _entries.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
    }

    public AllowlistEntry AddApp(string label, string path)
    {
        var resolved = PathPolicy.ValidateExecutable(path);
        var (mode, value) = BinaryPinning.CreatePin(resolved);
        return Add(AllowlistKind.App, label, resolved, mode, value);
    }

    /// <summary>Whatever the Tray app picker returned: a desktop exe or a Store app.</summary>
    public AllowlistEntry AddInstalled(string label, Platform.InstalledApp app) =>
        app.IsStoreApp ? AddStoreApp(label, app.Aumid!) : AddApp(label, app.ExePath);

    /// <summary>A Store/MSIX app by AUMID ("PackageFamilyName!AppId"); it must be installed for this user.</summary>
    public AllowlistEntry AddStoreApp(string label, string aumid)
    {
        if (!Platform.StoreApps.TryParseAumid(aumid, out var pfn)) throw new AllowlistValidationException("That is not a Store app id.");
        if (!Platform.StoreApps.IsInstalled(pfn)) throw new AllowlistValidationException("That Store app is not installed for this Windows account.");
        return Add(AllowlistKind.App, label, aumid, PinMode.Package, pfn);
    }

    public AllowlistEntry AddFolder(string label, string path) =>
        Add(AllowlistKind.Folder, label, PathPolicy.ValidateFolder(path), PinMode.None, null);

    public AllowlistEntry AddUrl(string label, string url) =>
        Add(AllowlistKind.Url, label, PathPolicy.ValidateUrl(url).AbsoluteUri, PinMode.None, null);

    /// <summary>A keyboard chord such as "Ctrl+Shift+M". Blocked chords (Ctrl+Alt+Del, Win+L) are rejected.</summary>
    public AllowlistEntry AddHotkey(string label, string chord)
    {
        if (!Input.KeyChord.TryParse(chord, out var parsed, out var error)) throw new AllowlistValidationException(error!);
        return Add(AllowlistKind.Hotkey, label, parsed!.ToString(), PinMode.None, null);
    }

    /// <summary>Text pasted via the clipboard. Stored encrypted; only its length is kept in clear.</summary>
    public AllowlistEntry AddSnippet(string label, string text)
    {
        var secret = SnippetVault.Protect(text);
        return Add(AllowlistKind.Snippet, label, $"{text.Length} chars", PinMode.None, null, secret);
    }

    /// <summary>Plaintext of a snippet entry, decrypted on demand; null if missing or undecryptable.</summary>
    public string? RevealSnippet(string id) =>
        Get(id) is { Kind: AllowlistKind.Snippet } e ? SnippetVault.Unprotect(e.Secret) : null;

    /// <summary>Re-approve after a <see cref="VerifyOutcome.Changed"/> (e.g. the user updated an unsigned tool).</summary>
    public AllowlistEntry Reapprove(string id)
    {
        var existing = Get(id) ?? throw new AllowlistValidationException("Unknown allowlist entry.");
        AllowlistEntry updated = existing.Kind switch
        {
            AllowlistKind.App => Repin(existing),
            AllowlistKind.Folder => existing with { Target = PathPolicy.ValidateFolder(existing.Target), ApprovedAt = _time.GetUtcNow() },
            _ => existing with { ApprovedAt = _time.GetUtcNow() },
        };
        Replace(updated);
        return updated;
    }

    public bool Remove(string id)
    {
        bool removed;
        lock (_gate)
        {
            removed = _entries.RemoveAll(e => e.Id == id) > 0;
            if (removed) Save();
        }
        if (removed) Changed?.Invoke();
        return removed;
    }

    private AllowlistEntry Repin(AllowlistEntry existing)
    {
        if (existing.Pin == PinMode.Package)
        {
            if (!Platform.StoreApps.IsInstalled(existing.PinValue ?? "")) throw new AllowlistValidationException("That Store app is not installed any more.");
            return existing with { ApprovedAt = _time.GetUtcNow() };
        }
        var resolved = PathPolicy.ValidateExecutable(existing.Target);
        var (mode, value) = BinaryPinning.CreatePin(resolved);
        return existing with { Target = resolved, Pin = mode, PinValue = value, ApprovedAt = _time.GetUtcNow() };
    }

    private AllowlistEntry Add(AllowlistKind kind, string label, string target, PinMode mode, string? value, string? secret = null)
    {
        label = label.Trim();
        if (label.Length is 0 or > 12) throw new AllowlistValidationException("Label must be 1-12 characters.");
        AllowlistEntry entry;
        lock (_gate)
        {
            entry = new AllowlistEntry
            {
                Id = UniqueId(kind, label),
                Kind = kind,
                Label = label,
                Target = target,
                Pin = mode,
                PinValue = value,
                Secret = secret,
                ApprovedAt = _time.GetUtcNow(),
            };
            _entries.Add(entry);
            Save();
        }
        Changed?.Invoke();
        return entry;
    }

    private void Replace(AllowlistEntry updated)
    {
        lock (_gate)
        {
            var i = _entries.FindIndex(e => e.Id == updated.Id);
            if (i < 0) throw new AllowlistValidationException("Unknown allowlist entry.");
            _entries[i] = updated;
            Save();
        }
        Changed?.Invoke();
    }

    private string UniqueId(AllowlistKind kind, string label)
    {
        var slug = new StringBuilder();
        foreach (var c in label.ToLowerInvariant())
            if (char.IsAsciiLetterOrDigit(c)) slug.Append(c);
            else if (slug.Length > 0 && slug[^1] != '-') slug.Append('-');
        var baseId = $"{kind.ToString().ToLowerInvariant()}.{(slug.Length > 0 ? slug.ToString().Trim('-') : "item")}";
        var id = baseId;
        for (var n = 2; _entries.Any(e => e.Id == id); n++) id = $"{baseId}-{n}";
        return id;
    }

    private static bool IsStructurallyValid(AllowlistEntry e) =>
        !string.IsNullOrWhiteSpace(e.Id) && !string.IsNullOrWhiteSpace(e.Target)
        && e.Kind switch
        {
            AllowlistKind.Url => Uri.TryCreate(e.Target, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps),
            AllowlistKind.App when e.Pin == PinMode.Package => Platform.StoreApps.TryParseAumid(e.Target, out var pfn) && pfn == e.PinValue,
            AllowlistKind.App or AllowlistKind.Folder => e.Pin != PinMode.Package && !e.Target.StartsWith(@"\\", StringComparison.Ordinal) && Path.IsPathFullyQualified(e.Target),
            AllowlistKind.Hotkey => Input.KeyChord.TryParse(e.Target, out _, out _),
            AllowlistKind.Snippet => !string.IsNullOrEmpty(e.Secret),
            _ => false,
        };

    private void Save() => JsonFile.Write(_path, _entries);
}
