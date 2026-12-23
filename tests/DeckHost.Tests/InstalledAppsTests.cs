using DeckHost.Core.Platform;
using Xunit;

namespace DeckHost.Tests;

public sealed class InstalledAppsTests : IDisposable
{
    private readonly string _user = TempDir.Create();
    private readonly string _common = TempDir.Create();
    private readonly Dictionary<string, (string, string)?> _links = new(StringComparer.OrdinalIgnoreCase);

    private sealed class FakeReader(Dictionary<string, (string, string)?> links) : IShortcutReader
    {
        public (string Target, string Arguments)? Read(string lnkPath) =>
            links.TryGetValue(Path.GetFileName(lnkPath), out var v) ? v : throw new IOException("corrupt");
    }

    public void Dispose()
    {
        TempDir.Delete(_user);
        TempDir.Delete(_common);
    }

    private void Link(string root, string relative, string target, string args = "")
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
        _links[Path.GetFileName(path)] = (target, args);
    }

    private IReadOnlyList<InstalledApp> Scan() =>
        InstalledApps.Scan([_user, _common, Path.Combine(_user, "missing")], new FakeReader(_links), p => !p.Contains("Gone", StringComparison.Ordinal));

    [Fact]
    public void Lists_plain_exe_shortcuts_sorted_and_deduplicated()
    {
        Link(_common, @"Programs\Google Chrome.lnk", @"C:\Program Files\Google\Chrome\Application\chrome.exe", "--source-shortcut-location=start-menu");
        Link(_user, @"Programs\Chrome.lnk", @"C:\Program Files\Google\Chrome\Application\chrome.exe");
        Link(_user, @"Programs\Tools\Zoom.lnk", @"C:\Users\me\AppData\Roaming\Zoom\bin\Zoom.exe");
        Link(_common, @"Programs\Word.lnk", @"C:\Program Files\Microsoft Office\root\Office16\WINWORD.EXE", "/prefetch:1");

        var apps = Scan();
        Assert.Equal(["Chrome", "Word", "Zoom"], apps.Select(a => a.Name));
        Assert.Equal(@"C:\Program Files\Google\Chrome\Application\chrome.exe", apps[0].ExePath);
    }

    [Fact]
    public void Skips_shortcuts_that_need_arguments_or_are_not_plain_local_exes()
    {
        Link(_user, "Discord.lnk", @"C:\Gone\Discord\Update.exe", "--processStart Discord.exe");   // stub exe missing
        Link(_user, "Docs.lnk", @"C:\Python\python.exe", "-m pydoc -b");
        Link(_user, "Chrome Work.lnk", @"C:\Chrome\chrome.exe", "--profile-directory=\"Profile 2\"");
        Link(_user, "Manual.lnk", @"C:\App\manual.pdf");
        Link(_user, "Share.lnk", @"\\server\share\tool.exe");
        Link(_user, "Old.lnk", @"C:\Gone\old.exe");
        Link(_user, "Uninstall Foo.lnk", @"C:\Foo\foo.exe");
        Link(_user, "Foo Remover.lnk", @"C:\Foo\unins000.exe");
        File.WriteAllText(Path.Combine(_user, "Broken.lnk"), "");   // reader throws: skipped, scan continues

        Assert.Empty(Scan());
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("--source-shortcut-location=start-menu", true)]
    [InlineData("/prefetch:1", true)]
    [InlineData("--profile-directory=Default", true)]
    [InlineData("--profile-directory=\"Profile 2\"", false)]
    [InlineData("--processStart Discord.exe", false)]
    [InlineData("/s", false)]
    public void Only_bookkeeping_arguments_are_harmless(string args, bool harmless)
    {
        Assert.Equal(harmless, InstalledApps.HarmlessArguments(args));
    }

    [Theory]
    [InlineData("Google Chrome", @"C:\x\chrome.exe", "Chrome")]
    [InlineData("Visual Studio Code", @"C:\x\Code.exe", "Studio Code")]
    [InlineData("Word", @"C:\x\WINWORD.EXE", "Word")]
    [InlineData("Intel®GraphicsSoftwareSuite", @"C:\x\igs.exe", "igs")]
    [InlineData("Intel®GraphicsSoftwareSuite", @"C:\x\IntelGraphicsSoftware.exe", "Intel®Graphi")]
    public void Suggested_labels_fit_twelve_characters(string name, string exe, string expected)
    {
        var label = InstalledApps.SuggestLabel(new InstalledApp(name, exe));
        Assert.Equal(expected, label);
        Assert.True(label.Length <= 12);
    }

    [Fact]
    public void Search_matches_every_word_in_name_or_file_name()
    {
        InstalledApp[] apps =
        [
            new("Google Chrome", @"C:\x\chrome.exe"),
            new("Word", @"C:\Office\WINWORD.EXE"),
            new("Windows PowerShell", @"C:\x\powershell.exe"),
        ];
        Assert.Equal(3, InstalledApps.Filter(apps, "  ").Count());
        Assert.Equal(["Word"], InstalledApps.Filter(apps, "winword").Select(a => a.Name));
        Assert.Equal(["Windows PowerShell"], InstalledApps.Filter(apps, "win power").Select(a => a.Name));
        Assert.Equal(["Google Chrome"], InstalledApps.Filter(apps, "CHROME").Select(a => a.Name));
    }
}
