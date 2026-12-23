using System.Text.Json;
using DeckHost.Core.Allowlist;
using DeckHost.Core.Input;
using DeckHost.Core.Platform;
using DeckHost.Core.Plugins;
using DeckHost.Core.Plugins.BuiltIn;

namespace DeckHost.Tests;

/// <summary>Foreground stand-in: what's in front can change between capture and send.</summary>
internal sealed class FakeProbe : IForegroundProbe
{
    public volatile ForegroundInfo Info = new(0x1234, 42, "notepad.exe", false);
    public int Reads;
    public ForegroundInfo Current() { Interlocked.Increment(ref Reads); return Info; }
    public volatile string? Title;
    public int TitleReads;
    public string? WindowTitle(nint hwnd) { Interlocked.Increment(ref TitleReads); return Title; }
}

internal sealed class FakeKeyboard : IKeyboard
{
    public volatile bool ModifierHeld;
    public List<IReadOnlyList<KeyStroke>> Sent { get; } = [];
    public Action? OnSend { get; set; }
    public bool AnyModifierHeld() => ModifierHeld;
    public void Send(IReadOnlyList<KeyStroke> strokes)
    {
        lock (Sent) Sent.Add(strokes);
        OnSend?.Invoke();
    }
}

internal sealed class FakeClipboard : IClipboard
{
    private uint _seq = 100;
    public string? Text;
    public List<string?> Writes { get; } = [];
    public string? ReadText() => Text;
    public uint SetPrivateText(string? text)
    {
        Text = text;
        Writes.Add(text);
        return ++_seq;
    }
    /// <summary>The user copies something themselves.</summary>
    public void UserCopies(string text) { Text = text; _seq++; }
    public uint SequenceNumber => _seq;
}

public sealed class KeyChordTests
{
    [Theory]
    [InlineData("ctrl+shift+m", "Ctrl+Shift+M")]
    [InlineData("Shift + Control + F5", "Ctrl+Shift+F5")]
    [InlineData("win+shift+s", "Shift+Win+S")]
    [InlineData("Alt+Tab", "Alt+Tab")]
    [InlineData("F13", "F13")]
    [InlineData("Ctrl+Plus", "Ctrl+Equals")]
    [InlineData("meta+e", "Win+E")]
    public void Parses_to_canonical_text(string input, string canonical) =>
        Assert.Equal(canonical, KeyChord.Parse(input).ToString());

    [Theory]
    [InlineData("Ctrl+Alt+Del")]
    [InlineData("ctrl+alt+delete")]
    [InlineData("Alt+Ctrl+Shift+Del")]
    [InlineData("Win+L")]
    [InlineData("Win+Shift+L")]
    public void System_reserved_chords_are_rejected(string chord)
    {
        Assert.False(KeyChord.TryParse(chord, out _, out var error));
        Assert.Contains("reserved", error);
    }

    [Fact]
    public void Blocked_chords_are_rejected_when_recorded_too()
    {
        Assert.Throws<FormatException>(() => KeyChord.FromPressed(0x2E, ctrl: true, alt: true, shift: false, win: false));
        Assert.Throws<FormatException>(() => KeyChord.FromPressed(0x4C, ctrl: false, alt: false, shift: false, win: true));
        Assert.Equal("Ctrl+L", KeyChord.FromPressed(0x4C, ctrl: true, alt: false, shift: false, win: false).ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("Ctrl+Shift")]
    [InlineData("Ctrl+Ctrl+A")]
    [InlineData("A+B")]
    [InlineData("Ctrl+Banana")]
    public void Malformed_chords_are_rejected(string chord) => Assert.False(KeyChord.TryParse(chord, out _, out _));

    [Fact]
    public void Strokes_press_modifiers_then_key_and_release_in_reverse()
    {
        var s = KeyChord.Parse("Ctrl+Shift+M").Strokes();
        Assert.Equal(
        [
            new KeyStroke(0x11, false), new KeyStroke(0x10, false),
            new KeyStroke(0x4D, false), new KeyStroke(0x4D, true),
            new KeyStroke(0x10, true), new KeyStroke(0x11, true),
        ], s);
    }

    [Fact]
    public void Scan_codes_mark_extended_keys()
    {
        Assert.Equal((ushort)0x1E, WindowsKeyboard.ScanCode(0x41).Scan); // A
        Assert.False(WindowsKeyboard.ScanCode(0x41).Extended);
        Assert.True(WindowsKeyboard.ScanCode(0x25).Extended);           // Left arrow
        Assert.True(WindowsKeyboard.ScanCode(0x5B).Extended);           // Left Win
        Assert.True(WindowsKeyboard.ScanCode(0x2E).Extended);           // Delete (not Numpad .)
        Assert.False(WindowsKeyboard.ScanCode(0x64).Extended);          // Numpad 4 stays numpad
    }
}

public sealed class InjectionGuardTests
{
    private readonly FakeProbe _probe = new();
    private readonly FakeKeyboard _keyboard = new();

    [Fact]
    public void Elevated_foreground_is_refused_with_admin_at_capture()
    {
        _probe.Info = _probe.Info with { Elevated = true };
        var c = new InjectionGuard(_probe, _keyboard).Capture();
        Assert.Equal(ResultCodes.Admin, c.BlockedCode);
        Assert.Null(c.Target);
    }

    [Fact]
    public void Hwnd_drift_aborts_without_sending()
    {
        var target = new InjectionGuard(_probe, _keyboard).Capture().Target!;
        _probe.Info = _probe.Info with { Hwnd = 0x9999 };
        Assert.Equal(ResultCodes.FocusChanged, target.Send(KeyChord.CtrlV));
        Assert.Empty(_keyboard.Sent);
    }

    [Fact]
    public void Window_turning_elevated_after_capture_is_refused()
    {
        var target = new InjectionGuard(_probe, _keyboard).Capture().Target!;
        _probe.Info = _probe.Info with { Elevated = true };
        Assert.Equal(ResultCodes.Admin, target.Send(KeyChord.CtrlV));
        Assert.Empty(_keyboard.Sent);
    }

    [Fact]
    public void Held_modifier_returns_release_keys()
    {
        var target = new InjectionGuard(_probe, _keyboard).Capture().Target!;
        _keyboard.ModifierHeld = true;
        Assert.Equal(ResultCodes.ReleaseKeys, target.Send(KeyChord.CtrlV));
        Assert.Empty(_keyboard.Sent);
    }

    [Fact]
    public void Same_window_and_no_modifiers_sends()
    {
        var target = new InjectionGuard(_probe, _keyboard).Capture().Target!;
        Assert.Null(target.Send(KeyChord.CtrlV));
        Assert.Single(_keyboard.Sent);
    }

    [Fact]
    public void No_foreground_window_is_refused()
    {
        _probe.Info = new ForegroundInfo(0, 0, null, false);
        Assert.Equal(ResultCodes.FocusChanged, new InjectionGuard(_probe, _keyboard).Capture().BlockedCode);
    }
}

/// <summary>The guard wired through the real dispatcher and WebSocket.</summary>
public sealed class InjectionPipelineTests
{
    private readonly FakeProbe _probe = new();
    private readonly FakeKeyboard _keyboard = new();

    private Task<TestHost> Start() => TestHost.StartAsync(injection: new InjectionGuard(_probe, _keyboard));

    [Fact]
    public async Task Elevated_foreground_returns_admin_and_never_executes()
    {
        await using var host = await Start();
        var (ws, _, _, _) = await host.ConnectPairedAsync();
        _probe.Info = _probe.Info with { Elevated = true };

        var result = await host.RunAsync(ws, "test.inject");
        Assert.False(result.GetProperty("ok").GetBoolean());
        Assert.Equal(ResultCodes.Admin, result.GetProperty("code").GetString());
        Assert.Equal(0, host.Plugin.Count);
        Assert.Empty(_keyboard.Sent);
    }

    [Fact]
    public async Task Target_is_captured_on_arrival_so_later_focus_change_aborts()
    {
        await using var host = await Start();
        var (ws, _, _, _) = await host.ConnectPairedAsync();
        host.Plugin.BeforeInject = () => _probe.Info = _probe.Info with { Hwnd = 0x7777 };

        var result = await host.RunAsync(ws, "test.inject");
        Assert.Equal(ResultCodes.FocusChanged, result.GetProperty("code").GetString());
        Assert.Empty(_keyboard.Sent);
    }

    [Fact]
    public async Task Held_modifier_returns_release_keys()
    {
        await using var host = await Start();
        var (ws, _, _, _) = await host.ConnectPairedAsync();
        _keyboard.ModifierHeld = true;

        var result = await host.RunAsync(ws, "test.inject");
        Assert.Equal(ResultCodes.ReleaseKeys, result.GetProperty("code").GetString());
        Assert.Empty(_keyboard.Sent);
    }

    [Fact]
    public async Task Clean_foreground_sends_to_the_captured_window()
    {
        await using var host = await Start();
        var (ws, _, _, _) = await host.ConnectPairedAsync();

        var result = await host.RunAsync(ws, "test.inject");
        Assert.True(result.GetProperty("ok").GetBoolean());
        Assert.Equal(0x1234, result.GetProperty("value").GetProperty("hwnd").GetInt64());
        Assert.Equal(TestPlugin.InjectStrokes, Assert.Single(_keyboard.Sent));
    }

    [Fact]
    public async Task Injection_is_refused_while_locked_before_any_probe()
    {
        await using var host = await Start();
        var (ws, _, _, _) = await host.ConnectPairedAsync();
        host.SecureDesktop.Value = true;

        var result = await host.RunAsync(ws, "test.inject");
        Assert.Equal(ResultCodes.PcLocked, result.GetProperty("code").GetString());
        Assert.Empty(_keyboard.Sent);
    }

    [Fact]
    public async Task Non_injection_actions_never_touch_the_foreground()
    {
        await using var host = await Start();
        var (ws, _, _, _) = await host.ConnectPairedAsync();
        _probe.Info = _probe.Info with { Elevated = true };

        Assert.True((await host.RunAsync(ws, "test.count")).GetProperty("ok").GetBoolean());
        Assert.Equal(0, _probe.Reads);
    }
}

public sealed class InputPluginTests : IDisposable
{
    private readonly string _dir = TempDir.Create();
    private readonly AllowlistStore _store;
    private readonly FakeClipboard _clipboard = new() { Text = "user's own text" };
    private readonly FakeProbe _probe = new();
    private readonly FakeKeyboard _keyboard = new();
    private readonly InputPlugin _plugin;
    private readonly PluginHarness _h;

    public InputPluginTests()
    {
        _store = new AllowlistStore(Path.Combine(_dir, "allowlist.json"));
        _plugin = new InputPlugin(_store, _clipboard);
        _h = new PluginHarness(_plugin);
    }

    public void Dispose()
    {
        _h.Dispose();
        TempDir.Delete(_dir);
    }

    private InjectionTarget Target() => new InjectionGuard(_probe, _keyboard).Capture().Target!;

    private async Task<ActionResult> RunAsync(string id, InjectionTarget? target = null)
    {
        var task = _plugin.ExecuteAsync(id, null, target ?? Target(), CancellationToken.None);
        // Let the paste reach its 300 ms restore wait, then advance fake time past it.
        for (var i = 0; i < 50 && !task.IsCompleted; i++)
        {
            await Task.Delay(10);
            _h.Time.Advance(TimeSpan.FromMilliseconds(100));
        }
        return await task;
    }

    [Fact]
    public void Snippet_text_is_never_stored_in_clear()
    {
        const string secret = "742 Evergreen Terrace, Springfield";
        var entry = _store.AddSnippet("Address", secret);

        var json = File.ReadAllText(Path.Combine(_dir, "allowlist.json"));
        Assert.DoesNotContain("Evergreen", json);
        Assert.Contains("\"snippet\"", json);
        Assert.Equal($"{secret.Length} chars", entry.Target);
        Assert.Equal(secret, _store.RevealSnippet(entry.Id));
        Assert.Equal(secret, new AllowlistStore(Path.Combine(_dir, "allowlist.json")).RevealSnippet(entry.Id));
    }

    [Fact]
    public void Snippets_over_2000_characters_are_rejected()
    {
        _store.AddSnippet("Max", new string('x', 2000));
        Assert.Throws<AllowlistValidationException>(() => _store.AddSnippet("Long", new string('x', 2001)));
        Assert.Throws<AllowlistValidationException>(() => _store.AddSnippet("Empty", ""));
    }

    [Fact]
    public void Hotkeys_are_stored_canonically_and_blocked_chords_rejected()
    {
        Assert.Equal("Ctrl+Shift+M", _store.AddHotkey("Mute", "shift+ctrl+m").Target);
        Assert.Throws<AllowlistValidationException>(() => _store.AddHotkey("Bad", "Ctrl+Alt+Del"));
        Assert.Throws<AllowlistValidationException>(() => _store.AddHotkey("Bad", "Win+L"));
    }

    [Fact]
    public void Hotkeys_and_snippets_require_injection_and_are_not_launchers()
    {
        var hk = _store.AddHotkey("Mute", "Ctrl+Shift+M");
        var sn = _store.AddSnippet("Sig", "Best,\nBM");
        Assert.StartsWith("hotkey.", hk.Id);
        Assert.StartsWith("snippet.", sn.Id);
        Assert.All(_plugin.Actions, a => Assert.True(a.RequiresInjection));
        Assert.All(_plugin.Actions, a => Assert.False(a.AllowedWhenLocked));
        Assert.Empty(new LauncherPlugin(_store, new FakeLauncher()).Actions);
    }

    [Fact]
    public async Task Hotkey_sends_its_chord()
    {
        var hk = _store.AddHotkey("Mute", "Ctrl+Shift+M");
        Assert.True((await RunAsync(hk.Id)).Ok);
        Assert.Equal(KeyChord.Parse("Ctrl+Shift+M").Strokes(), Assert.Single(_keyboard.Sent));
    }

    [Fact]
    public async Task Snippet_pastes_then_restores_the_users_clipboard()
    {
        var sn = _store.AddSnippet("Sig", "Best regards");
        string? onClipboardAtPaste = null;
        _keyboard.OnSend = () => onClipboardAtPaste = _clipboard.Text;

        Assert.True((await RunAsync(sn.Id)).Ok);
        Assert.Equal("Best regards", onClipboardAtPaste);
        Assert.Equal(KeyChord.CtrlV, Assert.Single(_keyboard.Sent));
        Assert.Equal("user's own text", _clipboard.Text);
        Assert.Equal(["Best regards", "user's own text"], _clipboard.Writes);
    }

    [Fact]
    public async Task Focus_drift_aborts_the_paste_and_restores_immediately()
    {
        var sn = _store.AddSnippet("Sig", "Best regards");
        var target = Target();
        _probe.Info = _probe.Info with { Hwnd = 0x5555 };

        Assert.Equal(ResultCodes.FocusChanged, (await RunAsync(sn.Id, target)).Code);
        Assert.Empty(_keyboard.Sent);
        Assert.Equal("user's own text", _clipboard.Text);
    }

    [Fact]
    public async Task Held_modifier_aborts_the_paste()
    {
        var sn = _store.AddSnippet("Sig", "Best regards");
        _keyboard.ModifierHeld = true;
        Assert.Equal(ResultCodes.ReleaseKeys, (await RunAsync(sn.Id)).Code);
        Assert.Empty(_keyboard.Sent);
        Assert.Equal("user's own text", _clipboard.Text);
    }

    [Fact]
    public async Task A_copy_by_the_user_during_the_restore_window_wins()
    {
        var sn = _store.AddSnippet("Sig", "Best regards");
        _keyboard.OnSend = () => _clipboard.UserCopies("copied meanwhile");

        Assert.True((await RunAsync(sn.Id)).Ok);
        Assert.Equal("copied meanwhile", _clipboard.Text);
        Assert.Equal(["Best regards"], _clipboard.Writes);
    }

    [Fact]
    public async Task Without_a_captured_target_nothing_is_injected()
    {
        var hk = _store.AddHotkey("Mute", "Ctrl+Shift+M");
        Assert.Equal(ResultCodes.Unsupported, (await _plugin.ExecuteAsync(hk.Id, null, CancellationToken.None)).Code);
        Assert.Empty(_keyboard.Sent);
    }

    [Fact]
    public void Verify_reports_ok_for_hotkeys_and_snippets()
    {
        Assert.Equal(VerifyOutcome.Ok, BinaryPinning.Verify(_store.AddHotkey("Mute", "Ctrl+Shift+M")));
        Assert.Equal(VerifyOutcome.Ok, BinaryPinning.Verify(_store.AddSnippet("Sig", "hi")));
        var tampered = _store.AddSnippet("Sig2", "hi") with { Secret = Convert.ToBase64String(new byte[40]) };
        Assert.Equal(VerifyOutcome.Changed, BinaryPinning.Verify(tampered));
    }

    [Fact]
    public void Snippet_text_appears_in_no_published_state()
    {
        _store.AddSnippet("Sig", "TOP-SECRET-PHRASE");
        var catalog = JsonSerializer.Serialize(_h.State("catalog"));
        Assert.DoesNotContain("TOP-SECRET-PHRASE", catalog);
    }
}
