using System.Text.RegularExpressions;
using Windows.Management.Deployment;
using Windows.Win32.UI.Shell;

namespace DeckHost.Core.Platform;

/// <summary>
/// Microsoft Store / MSIX apps (new Teams, new Outlook, Claude...). They have no launchable .exe, so they are
/// identified by their AUMID ("PackageFamilyName!AppId") and started with IApplicationActivationManager, with no
/// arguments. The package family name embeds a hash of the publisher's signing certificate, so pinning it pins
/// the publisher (SPEC §2).
/// </summary>
public static partial class StoreApps
{
    [GeneratedRegex(@"^(?<pfn>[A-Za-z0-9][A-Za-z0-9.\-]{0,49}_[a-z0-9]{13})!(?<app>[A-Za-z][A-Za-z0-9.\-_]{0,63})$", RegexOptions.CultureInvariant)]
    private static partial Regex AumidPattern();

    /// <summary>Structural check only; says nothing about whether it is installed.</summary>
    public static bool TryParseAumid(string? aumid, out string packageFamilyName)
    {
        var m = AumidPattern().Match(aumid ?? "");
        packageFamilyName = m.Success ? m.Groups["pfn"].Value : "";
        return m.Success;
    }

    /// <summary>Apps the current user sees in Start, from every installed non-framework package.</summary>
    public static IReadOnlyList<InstalledApp> List()
    {
        var apps = new List<InstalledApp>();
        foreach (var package in new PackageManager().FindPackagesForUser(""))
        {
            try
            {
                if (package.IsFramework || package.IsResourcePackage || package.IsBundle) continue;
                foreach (var entry in package.GetAppListEntriesAsync().AsTask().GetAwaiter().GetResult())
                {
                    var name = entry.DisplayInfo.DisplayName;
                    var aumid = entry.AppUserModelId;
                    if (string.IsNullOrWhiteSpace(name) || !TryParseAumid(aumid, out _)) continue;
                    apps.Add(new InstalledApp(name.Trim(), "", Aumid: aumid));
                }
            }
            catch (Exception) { /* a broken or half-installed package: skip it */ }
        }
        return apps;
    }

    public static bool IsInstalled(string packageFamilyName)
    {
        try { return new PackageManager().FindPackagesForUser("", packageFamilyName).Any(); }
        catch (Exception) { return false; }
    }

    /// <summary>The app's logo as a size×size PNG, trimmed of the tile padding (see <see cref="LogoTrim"/>), or null.</summary>
    public static byte[]? LogoPng(string aumid, int size)
    {
        if (!TryParseAumid(aumid, out var pfn)) return null;
        try
        {
            foreach (var package in new PackageManager().FindPackagesForUser("", pfn))
                foreach (var entry in package.GetAppListEntriesAsync().AsTask().GetAwaiter().GetResult())
                {
                    if (!string.Equals(entry.AppUserModelId, aumid, StringComparison.OrdinalIgnoreCase)) continue;
                    // Ask for a big asset: the mark is only ~35-50% of it, and it gets enlarged after trimming.
                    var reference = entry.DisplayInfo.GetLogo(new Windows.Foundation.Size(256, 256));
                    using var winrt = reference.OpenReadAsync().AsTask().GetAwaiter().GetResult();
                    using var stream = winrt.AsStreamForRead();
                    using var copy = new MemoryStream();
                    stream.CopyTo(copy);
                    var bytes = copy.ToArray();
                    return bytes.Length is > 8 and < 1024 * 1024 && bytes[0] == 0x89 && bytes[1] == (byte)'P' ? LogoTrim.Normalize(bytes, size) : null;
                }
        }
        catch (Exception) { /* no logo */ }
        return null;
    }

    /// <summary>Starts the app with no arguments. Throws COMException when Windows refuses.</summary>
    public static unsafe void Activate(string aumid)
    {
        if (!TryParseAumid(aumid, out _)) throw new ArgumentException("Not an app id.", nameof(aumid));
        var manager = (IApplicationActivationManager)new ApplicationActivationManager();
        try
        {
            fixed (char* id = aumid)
                manager.ActivateApplication(id, null, ACTIVATEOPTIONS.AO_NONE, out _);
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.ReleaseComObject(manager);
        }
    }
}
