using DeckHost.Core.Allowlist;

namespace DeckHost.Tests;

/// <summary>M1: path/arg/UNC rejection, URL scheme rules, and approval-time pinning → CHANGED.</summary>
public sealed class AllowlistTests : IDisposable
{
    private readonly string _dir = TempDir.Create();
    private readonly AllowlistStore _store;

    public AllowlistTests() => _store = new AllowlistStore(Path.Combine(_dir, "allowlist.json"));

    public void Dispose() => TempDir.Delete(_dir);

    private static string Cmd => Path.Combine(Environment.SystemDirectory, "cmd.exe");

    [Theory]
    [InlineData(@"\\server\share\app.exe")]
    [InlineData("//server/share/app.exe")]
    [InlineData(@"\\?\C:\Windows\System32\cmd.exe")]
    [InlineData(@"\\.\C:\Windows\System32\cmd.exe")]
    [InlineData(@"\\?\UNC\server\share\app.exe")]
    public void Unc_and_device_paths_are_rejected(string path)
    {
        var ex = Assert.Throws<AllowlistValidationException>(() => _store.AddApp("x", path));
        Assert.Contains("UNC", ex.Message);
    }

    [Theory]
    [InlineData(@"C:\Windows\System32\cmd.exe /c calc")]
    [InlineData(@"C:\Windows\System32\cmd.exe -x")]
    [InlineData("\"C:\\Windows\\System32\\cmd.exe\" /c calc")]
    public void Arguments_are_rejected(string path)
    {
        Assert.Throws<AllowlistValidationException>(() => _store.AddApp("x", path));
    }

    [Theory]
    [InlineData("cmd.exe")]
    [InlineData(@"..\cmd.exe")]
    [InlineData(@"System32\cmd.exe")]
    [InlineData("")]
    public void Relative_or_empty_paths_are_rejected(string path)
    {
        Assert.Throws<AllowlistValidationException>(() => _store.AddApp("x", path));
    }

    [Fact]
    public void Non_exe_files_are_rejected()
    {
        var bat = Path.Combine(_dir, "run.bat");
        File.WriteAllText(bat, "echo hi");
        var ex = Assert.Throws<AllowlistValidationException>(() => _store.AddApp("x", bat));
        Assert.Contains(".exe", ex.Message);
    }

    [Fact]
    public void Trusted_location_needs_no_content_pin()
    {
        var entry = _store.AddApp("Cmd", Cmd);
        Assert.Equal(PinMode.None, entry.Pin);
        Assert.Equal("app.cmd", entry.Id);
        Assert.Equal(VerifyOutcome.Ok, BinaryPinning.Verify(entry));
    }

    [Fact]
    public void Swapped_unsigned_binary_is_changed_until_reapproved()
    {
        var exe = Path.Combine(_dir, "tool.exe");
        File.WriteAllBytes(exe, [0x4D, 0x5A, 1, 2, 3, 4]);
        var entry = _store.AddApp("Tool", exe);
        Assert.Equal(PinMode.Sha256, entry.Pin);
        Assert.Equal(VerifyOutcome.Ok, BinaryPinning.Verify(entry));

        File.WriteAllBytes(exe, [0x4D, 0x5A, 9, 9, 9, 9]);
        Assert.Equal(VerifyOutcome.Changed, BinaryPinning.Verify(_store.Get(entry.Id)!));

        _store.Reapprove(entry.Id);
        Assert.Equal(VerifyOutcome.Ok, BinaryPinning.Verify(_store.Get(entry.Id)!));
    }

    [Fact]
    public void Signed_binary_outside_trusted_locations_pins_the_publisher()
    {
        var dotnet = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
        Assert.True(File.Exists(dotnet), "test needs an Authenticode-signed exe");
        var copy = Path.Combine(_dir, "signed.exe");
        File.Copy(dotnet, copy);

        var entry = _store.AddApp("Signed", copy);
        Assert.Equal(PinMode.Authenticode, entry.Pin);
        Assert.Contains("Microsoft", entry.PinValue);
        Assert.Equal(VerifyOutcome.Ok, BinaryPinning.Verify(entry));

        File.WriteAllBytes(copy, [0x4D, 0x5A, 0, 0]);
        Assert.Equal(VerifyOutcome.Changed, BinaryPinning.Verify(entry));
    }

    [Fact]
    public void Deleted_binary_is_missing()
    {
        var exe = Path.Combine(_dir, "gone.exe");
        File.WriteAllBytes(exe, [0x4D, 0x5A]);
        var entry = _store.AddApp("Gone", exe);
        File.Delete(exe);
        Assert.Equal(VerifyOutcome.Missing, BinaryPinning.Verify(entry));
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///C:/Windows/System32/cmd.exe")]
    [InlineData("ftp://example.com/")]
    [InlineData("ms-settings:display")]
    [InlineData("http://user:pass@example.com/")]
    [InlineData("example.com")]
    public void Only_plain_http_and_https_urls_are_allowed(string url)
    {
        Assert.Throws<AllowlistValidationException>(() => _store.AddUrl("x", url));
    }

    [Fact]
    public void Https_url_is_accepted()
    {
        var entry = _store.AddUrl("Mail", "https://mail.example.com/inbox");
        Assert.Equal(AllowlistKind.Url, entry.Kind);
        Assert.Equal("url.mail", entry.Id);
    }

    [Fact]
    public void Labels_longer_than_12_characters_are_rejected()
    {
        Assert.Throws<AllowlistValidationException>(() => _store.AddUrl("Thirteen-char", "https://example.com/"));
    }

    [Fact]
    public void Ids_are_unique_and_entries_persist()
    {
        var a = _store.AddUrl("Docs", "https://a.example/");
        var b = _store.AddUrl("Docs", "https://b.example/");
        Assert.NotEqual(a.Id, b.Id);

        var reloaded = new AllowlistStore(Path.Combine(_dir, "allowlist.json"));
        Assert.Equal(2, reloaded.List().Count);
    }

    [Fact]
    public void Hand_added_unc_entry_is_dropped_on_load()
    {
        File.WriteAllText(Path.Combine(_dir, "allowlist.json"), """
            [{"id":"app.evil","kind":"app","label":"Evil","target":"\\\\server\\share\\evil.exe","pin":"none"}]
            """);
        Assert.Empty(new AllowlistStore(Path.Combine(_dir, "allowlist.json")).List());
    }
}
