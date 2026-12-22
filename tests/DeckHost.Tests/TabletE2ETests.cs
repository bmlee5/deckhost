using DeckHost.Core.Config;
using DeckHost.Core.Plugins.BuiltIn;

namespace DeckHost.Tests;

/// <summary>
/// The shipped tablet page in a real headless Chrome against a real DeckServer (SPEC §7 M4): pairing, live state,
/// taps, host confirmation, an outage with an action in flight, reload during an outage via sw.js, and lost storage.
/// Skipped (passes trivially) on machines without Chrome.
/// </summary>
public sealed class TabletE2ETests
{
    private static readonly string WebRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");

    private static string Tile(int slot) => $"document.querySelector('[data-key=\"deck:default:{slot}\"]')";
    private const string Badge = "document.getElementById('badge').textContent";
    private const string PairVisible = "!document.getElementById('pair').classList.contains('hidden')";
    private const string VeilVisible = "!document.getElementById('veil').classList.contains('hidden')";

    [Fact]
    public async Task Pair_tap_confirm_outage_and_recovery_in_a_real_browser()
    {
        if (Cdp.FindChrome() is null) return;

        var mic = new FakeMic();
        await using var host = await TestHost.StartAsync(webRoot: WebRoot, addPlugins: r => r.Registry.Add(new MicPlugin(() => mic)));
        host.Runtime.PublishDeck(new DeckConfig(1, "default",
        [
            new DeckProfile("default", "Default",
            [
                new DeckTile(0, "Count", "test.count"),
                new DeckTile(1, "Mic", "mic.toggle"),
                new DeckTile(2, "Confirm", "test.confirm"),
                new DeckTile(3, "Slow", "test.slow"),
                new DeckTile(4, "Gone", "app.removed"),
            ]),
        ], []));

        await using var page = await Cdp.LaunchAsync(host.Origin);
        Assert.NotNull(page);

        // No device in storage → Pair Device. Pair with the PIN the Tray would show.
        await page.WaitAsync(PairVisible, because: "pair screen");
        var pin = host.Pairing.OpenWindow()!;
        await page.EvalAsync($"document.getElementById('pin').value = '{pin}'; document.getElementById('pairBtn').click(); 0");
        await page.WaitAsync($"{Badge} === 'LIVE'", because: "connected after pairing");
        await page.WaitAsync($"{Tile(0)} && {Tile(0)}.textContent.indexOf('Count') === 0");
        Assert.Equal("MISSING", await page.TextAsync($"{Tile(4)}.querySelector('.sub').textContent"));

        // A tap runs the action exactly once and the tile settles.
        await page.EvalAsync($"{Tile(0)}.click(); 0");
        await Eventually.TrueAsync(() => host.Plugin.Count == 1);
        await page.WaitAsync($"!{Tile(0)}.classList.contains('st-pending')");

        // Mic state comes from the host, not from the tap.
        await page.EvalAsync($"{Tile(1)}.click(); 0");
        await page.WaitAsync($"{Tile(1)}.querySelector('.sub').textContent === 'MUTED'", because: "mic muted on host");
        Assert.True(mic.Muted);

        // Host-enforced confirmation: TAP AGAIN appears only after the nonce; the second tap runs it.
        await page.EvalAsync($"{Tile(2)}.click(); 0");
        await page.WaitAsync($"{Tile(2)}.querySelector('.status').textContent === 'TAP AGAIN'");
        Assert.Equal(1, host.Plugin.Count);
        await Task.Delay(300);
        host.Time.Advance(TimeSpan.FromMilliseconds(300));   // the host checks the 200ms gap on its own clock
        await page.EvalAsync($"{Tile(2)}.click(); 0");
        await Eventually.TrueAsync(() => host.Plugin.Count == 2);

        // Outage with an action in flight: CHECK PC, OFFLINE veil after 1.5s, then the same host comes back
        // and the ring buffer resolves the tile. The action never runs twice.
        await page.EvalAsync($"{Tile(3)}.click(); 0");
        await Eventually.TrueAsync(() => host.Plugin.Count == 2);       // test.slow counts after 1.5s
        await host.StopServerAsync();
        await page.WaitAsync($"{Tile(3)}.classList.contains('st-checkPc')", because: "in-flight tap marked CHECK PC");
        await page.WaitAsync($"{Badge} === 'OFFLINE'");
        await page.WaitAsync(VeilVisible, because: "offline veil");
        await page.EvalAsync($"{Tile(0)}.click(); 0");                  // tap during the outage
        await Eventually.TrueAsync(() => host.Plugin.Count == 3, timeoutMs: 4000);   // slow action finished on the host
        await host.RestartServerAsync();
        await page.WaitAsync($"{Badge} === 'LIVE'", timeoutMs: 8000, because: "reconnected");
        await page.WaitAsync($"!{Tile(3)}.classList.contains('st-checkPc')", because: "CHECK PC resolved via ring buffer");
        await page.WaitAsync($"!({VeilVisible})");
        await Task.Delay(500);
        Assert.Equal(3, host.Plugin.Count);                              // nothing replayed, outage tap not queued

        // Reload during an outage: the service worker serves WAITING FOR PC and recovers by itself.
        await page.WaitAsync("navigator.serviceWorker.controller !== null", because: "service worker in control");
        await host.StopServerAsync();
        await page.EvalAsync("location.reload(); 0");
        await page.WaitAsync("document.body && document.body.textContent.indexOf('WAITING FOR PC') >= 0", because: "sw.js offline page");
        await host.RestartServerAsync();
        await page.WaitAsync($"document.getElementById('badge') && {Badge} === 'LIVE'", timeoutMs: 12000, because: "auto-recovered after outage");

        // Storage cleared → Pair Device.
        await page.EvalAsync("localStorage.clear(); location.reload(); 0");
        await page.WaitAsync($"document.getElementById('pair') && {PairVisible}", because: "pair screen after storage loss");
    }
}
