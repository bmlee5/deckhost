using System.Drawing.Imaging;
using DeckHost.Core.Platform;

namespace DeckHost;

/// <summary>96px exe icons as PNG data URIs for the tablet (crisp at the tablet's ~1.33 DPR).</summary>
internal sealed class ExeIconSource : IIconSource
{
    public string? PngDataUri(string exePath)
    {
        if (!File.Exists(exePath)) return null;
        using var icon = Icon.ExtractIcon(exePath, 0, 96);
        if (icon is null) return null;
        using var bmp = icon.ToBitmap();
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return IconCache.Prefix + Convert.ToBase64String(ms.ToArray());
    }

    public string? PackageLogoDataUri(string aumid) =>
        StoreApps.LogoPng(aumid, 96) is { } png ? IconCache.Prefix + Convert.ToBase64String(png) : null;
}
