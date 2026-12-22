using Microsoft.Win32;

namespace DeckHost;

/// <summary>Optional autostart through the per-user Run key (no admin, SPEC §1).</summary>
internal static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "DeckHost";

    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) is string value && value.Contains(ExePath(), StringComparison.OrdinalIgnoreCase);
    }

    public static void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue(ValueName, $"\"{ExePath()}\"");
        else key.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    private static string ExePath() => Environment.ProcessPath ?? Application.ExecutablePath;
}
