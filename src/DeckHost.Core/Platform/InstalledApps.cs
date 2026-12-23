using Windows.Win32;
using Windows.Win32.System.Com;
using Windows.Win32.UI.Shell;

namespace DeckHost.Core.Platform;

/// <summary>
/// An app the user can pick in the Tray instead of browsing for its .exe: either a desktop app (<see cref="ExePath"/>)
/// or a Store/MSIX app (<see cref="Aumid"/>, ExePath empty). <see cref="Pinned"/> = pinned to the taskbar.
/// </summary>
public sealed record InstalledApp(string Name, string ExePath, bool Pinned = false, string? Aumid = null)
{
    public bool IsStoreApp => Aumid is not null;

    /// <summary>What the allowlist stores as the entry's target.</summary>
    public string Target => Aumid ?? ExePath;
}

/// <summary>What a .lnk points at; null when it can't be read.</summary>
public interface IShortcutReader
{
    (string Target, string Arguments)? Read(string lnkPath);
}

/// <summary>
/// Start-menu and taskbar apps. Only shortcuts that start an existing .exe without meaningful arguments are listed
/// (bookkeeping flags such as Chrome's `--source-shortcut-location` don't count; Squirrel "Update.exe --processStart"
/// links map to their stub exe): DeckHost never launches with arguments (SPEC §2). Uninstallers and help links are skipped.
/// Picking one still goes through AllowlistStore.AddApp (path policy + pinning).
/// </summary>
public static class InstalledApps
{
    private static readonly string[] Noise = ["uninstall", "uninst", "unins0", "readme", "help", "documentation", "release notes", "license", "website"];

    public static IReadOnlyList<string> DefaultRoots() =>
    [
        Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
    ];

    /// <summary>Where Windows keeps the user's taskbar pins (.lnk files).</summary>
    public static string TaskbarRoot() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");

    /// <summary>
    /// Everything the picker shows: Start-menu and taskbar shortcuts plus Store apps, one row per target,
    /// taskbar pins first. A Store app counts as pinned when a taskbar shortcut has its name (those shortcuts
    /// carry no file path).
    /// </summary>
    public static IReadOnlyList<InstalledApp> Collect(IEnumerable<string> startRoots, string? taskbarRoot, IShortcutReader reader,
        IEnumerable<InstalledApp> storeApps, Func<string, bool>? fileExists = null)
    {
        var pinnedNames = new HashSet<string>(StringComparer.CurrentCultureIgnoreCase);
        var pinned = taskbarRoot is null ? [] : Scan([taskbarRoot], reader, fileExists, pinnedNames);
        var all = new Dictionary<string, InstalledApp>(StringComparer.OrdinalIgnoreCase);
        foreach (var app in Scan(startRoots, reader, fileExists)) all[app.Target] = app;
        foreach (var app in pinned) all[app.Target] = (all.TryGetValue(app.Target, out var s) ? s : app) with { Pinned = true };
        foreach (var app in storeApps)
            all.TryAdd(app.Target, app with { Pinned = pinnedNames.Contains(app.Name) });
        return all.Values
            .OrderByDescending(a => a.Pinned)
            .ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public static IReadOnlyList<InstalledApp> Scan(IEnumerable<string> roots, IShortcutReader reader, Func<string, bool>? fileExists = null,
        ISet<string>? unresolvedNames = null)
    {
        fileExists ??= File.Exists;
        var byTarget = new Dictionary<string, InstalledApp>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
            IEnumerable<string> links;
            try
            {
                links = Directory.EnumerateFiles(root, "*.lnk", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true });
            }
            catch (Exception) { continue; }

            foreach (var lnk in links)
            {
                var name = Path.GetFileNameWithoutExtension(lnk);
                if (IsNoise(name)) continue;
                (string Target, string Arguments)? link;
                try { link = reader.Read(lnk); }
                catch (Exception) { continue; }
                if (link is null) { unresolvedNames?.Add(name); continue; }   // Store-app and shell-folder shortcuts
                var target = SquirrelStub(link.Value, fileExists) ?? (HarmlessArguments(link.Value.Arguments) ? link.Value.Target : null);
                if (target is null) continue;
                if (!target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || target.StartsWith(@"\\", StringComparison.Ordinal)) continue;
                if (IsNoise(Path.GetFileNameWithoutExtension(target)) || !fileExists(target)) continue;
                // Same exe from both menus: keep the shorter name ("Chrome" over "Google Chrome (2)").
                if (byTarget.TryGetValue(target, out var seen) && seen.Name.Length <= name.Length) continue;
                byTarget[target] = new InstalledApp(name, target);
            }
        }
        return byTarget.Values.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static readonly System.Text.RegularExpressions.Regex ProcessStart = new(
        @"^--processStart\s+""?(?<exe>[^""\\/:*?<>|]+\.exe)""?$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// Squirrel installs (Discord, Slack...) link to "Update.exe --processStart App.exe" and keep a stub App.exe next to
    /// Update.exe that starts the current version: that stub launches the same app with no arguments.
    /// </summary>
    internal static string? SquirrelStub((string Target, string Arguments) link, Func<string, bool> fileExists)
    {
        if (!string.Equals(Path.GetFileName(link.Target), "Update.exe", StringComparison.OrdinalIgnoreCase)) return null;
        var m = ProcessStart.Match(link.Arguments.Trim());
        if (!m.Success) return null;
        var stub = Path.Combine(Path.GetDirectoryName(link.Target) ?? "", m.Groups["exe"].Value);
        return fileExists(stub) ? stub : null;
    }
    /// <summary>Flags that only record where the shortcut was clicked; launching without them opens the same app.</summary>
    private static readonly System.Text.RegularExpressions.Regex Harmless = new(
        @"^(--source-shortcut-location=[\w-]+|/prefetch:\d+|--profile-directory=""?Default""?)$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal static bool HarmlessArguments(string arguments) =>
        arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(Harmless.IsMatch);

    private static bool IsNoise(string name)
    {
        foreach (var n in Noise)
            if (name.Contains(n, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>A tile label that fits 12 characters: "Google Chrome" → "Chrome", else the exe name, else cut.</summary>
    public static string SuggestLabel(InstalledApp app)
    {
        const int Max = 12;
        var words = app.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var skip = 0; skip < words.Length; skip++)
        {
            var candidate = string.Join(' ', words.Skip(skip));
            if (candidate.Length <= Max) return candidate;
        }
        var exe = Path.GetFileNameWithoutExtension(app.ExePath);
        return exe.Length <= Max ? exe : app.Name[..Max].TrimEnd();
    }

    /// <summary>Case-insensitive search over name and file name; every word must appear.</summary>
    public static IEnumerable<InstalledApp> Filter(IEnumerable<InstalledApp> apps, string? query)
    {
        var words = (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return words.Length == 0 ? apps : apps.Where(a => words.All(w =>
            a.Name.Contains(w, StringComparison.CurrentCultureIgnoreCase) ||
            Path.GetFileName(a.ExePath).Contains(w, StringComparison.OrdinalIgnoreCase)));
    }
}

/// <summary>Reads .lnk files through the shell's IShellLinkW (expands environment variables, follows moved targets).</summary>
public sealed unsafe class ShellLinkReader : IShortcutReader
{
    public (string Target, string Arguments)? Read(string lnkPath)
    {
        var link = (IShellLinkW)new ShellLink();
        try
        {
            ((IPersistFile)link).Load(lnkPath, STGM.STGM_READ);
            const int Max = 1024;
            var target = stackalloc char[Max];
            var args = stackalloc char[Max];
            target[0] = '\0';
            args[0] = '\0';
            link.GetPath(target, Max, null, 0);
            link.GetArguments(args, Max);
            var t = new string(target);
            return t.Length == 0 ? null : (t, new string(args));
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.ReleaseComObject(link);
        }
    }
}
