using Windows.Win32;
using Windows.Win32.System.Com;
using Windows.Win32.UI.Shell;

namespace DeckHost.Core.Platform;

/// <summary>An app the user can pick in the Tray instead of browsing for its .exe.</summary>
public sealed record InstalledApp(string Name, string ExePath);

/// <summary>What a .lnk points at; null when it can't be read.</summary>
public interface IShortcutReader
{
    (string Target, string Arguments)? Read(string lnkPath);
}

/// <summary>
/// Start-menu apps (per-user and all-users). Only shortcuts that start an existing .exe without meaningful arguments
/// are listed (bookkeeping flags such as Chrome's `--source-shortcut-location` don't count): DeckHost never launches with arguments (SPEC §2), so a shortcut that needs them (e.g. "Update.exe
/// --processStart") would not start the same thing. Uninstallers and help/readme links are skipped.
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

    public static IReadOnlyList<InstalledApp> Scan(IEnumerable<string> roots, IShortcutReader reader, Func<string, bool>? fileExists = null)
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
                if (link is not { } l || !HarmlessArguments(l.Arguments)) continue;
                var target = l.Target;
                if (!target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || target.StartsWith(@"\\", StringComparison.Ordinal)) continue;
                if (IsNoise(Path.GetFileNameWithoutExtension(target)) || !fileExists(target)) continue;
                // Same exe from both menus: keep the shorter name ("Chrome" over "Google Chrome (2)").
                if (byTarget.TryGetValue(target, out var seen) && seen.Name.Length <= name.Length) continue;
                byTarget[target] = new InstalledApp(name, target);
            }
        }
        return byTarget.Values.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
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
