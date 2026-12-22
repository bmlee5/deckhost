namespace DeckHost.Core.Config;

/// <summary>Per-user data locations. Everything lives under %LOCALAPPDATA%\DeckHost (no admin).</summary>
public sealed class AppPaths
{
    public AppPaths(string root)
    {
        Root = Path.GetFullPath(root);
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(LogDirectory);
    }

    public static AppPaths Default() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeckHost"));

    public string Root { get; }
    public string DevicesFile => Path.Combine(Root, "devices.json");
    public string AllowlistFile => Path.Combine(Root, "allowlist.json");
    public string DeckFile => Path.Combine(Root, "deck.json");
    public string SettingsFile => Path.Combine(Root, "settings.json");
    public string LogDirectory => Path.Combine(Root, "logs");
}
