namespace DeckHost.Core.Platform;

/// <summary>
/// App icons for the tablet, as data:image/png URIs (the page's CSP allows img-src data:). Implemented by the
/// tray (System.Drawing); null when an icon can't be read.
/// </summary>
public interface IIconSource
{
    string? PngDataUri(string exePath);

    /// <summary>A Store app's logo by AUMID.</summary>
    string? PackageLogoDataUri(string aumid) => null;
}

public static class IconCache
{
    public const string Prefix = "data:image/png;base64,";

    /// <summary>Wraps a source with a per-target cache (exe path or Store AUMID) and swallows failures.</summary>
    public static Func<string, string?> Cached(IIconSource? source)
    {
        if (source is null) return _ => null;
        var cache = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        return path =>
        {
            lock (cache)
            {
                if (cache.TryGetValue(path, out var hit)) return hit;
                string? uri = null;
                try { uri = StoreApps.TryParseAumid(path, out _) ? source.PackageLogoDataUri(path) : source.PngDataUri(path); } catch (Exception) { }
                if (uri is not null && !uri.StartsWith(Prefix, StringComparison.Ordinal)) uri = null;
                if (cache.Count > 128) cache.Clear();
                cache[path] = uri;
                return uri;
            }
        };
    }
}
