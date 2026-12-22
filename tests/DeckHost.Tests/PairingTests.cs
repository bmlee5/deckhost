using DeckHost.Core.Security;
using Microsoft.Extensions.Time.Testing;

namespace DeckHost.Tests;

/// <summary>M1: 120s pairing window, 6-digit PIN, 5-failure global 15-minute lockout.</summary>
public sealed class PairingTests : IDisposable
{
    private readonly string _dir = TempDir.Create();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly PairingService _pairing;

    public PairingTests()
    {
        _pairing = new PairingService(new DeviceStore(Path.Combine(_dir, "devices.json"), _time), _time);
    }

    public void Dispose() => TempDir.Delete(_dir);

    private static string Wrong(string pin) => pin == "000000" ? "111111" : "000000";

    [Fact]
    public void Pairing_is_closed_until_opened()
    {
        Assert.Equal(PairOutcome.WindowClosed, _pairing.TryPair("123456", null).Outcome);
    }

    [Fact]
    public void Correct_pin_pairs_once_then_window_closes()
    {
        var pin = _pairing.OpenWindow()!;
        Assert.Matches("^[0-9]{6}$", pin);
        var ok = _pairing.TryPair(pin, "Tab");
        Assert.Equal(PairOutcome.Paired, ok.Outcome);
        Assert.NotNull(ok.Token);
        Assert.Equal(PairOutcome.WindowClosed, _pairing.TryPair(pin, "Tab").Outcome);
    }

    [Fact]
    public void Window_expires_after_120_seconds()
    {
        var pin = _pairing.OpenWindow()!;
        _time.Advance(TimeSpan.FromSeconds(121));
        Assert.Equal(PairOutcome.WindowClosed, _pairing.TryPair(pin, null).Outcome);
    }

    [Fact]
    public void Five_wrong_pins_lock_out_for_15_minutes()
    {
        var pin = _pairing.OpenWindow()!;
        for (var i = 1; i <= 4; i++)
        {
            var r = _pairing.TryPair(Wrong(pin), null);
            Assert.Equal(PairOutcome.WrongPin, r.Outcome);
            Assert.Equal(5 - i, r.AttemptsLeft);
        }
        Assert.Equal(PairOutcome.LockedOut, _pairing.TryPair(Wrong(pin), null).Outcome);

        // Even the right PIN is refused, and the window cannot be reopened.
        Assert.Equal(PairOutcome.LockedOut, _pairing.TryPair(pin, null).Outcome);
        Assert.Null(_pairing.OpenWindow());

        _time.Advance(TimeSpan.FromMinutes(14));
        Assert.Null(_pairing.OpenWindow());

        _time.Advance(TimeSpan.FromMinutes(1.1));
        var fresh = _pairing.OpenWindow();
        Assert.NotNull(fresh);
        Assert.Equal(PairOutcome.Paired, _pairing.TryPair(fresh, null).Outcome);
    }

    [Fact]
    public void Failures_count_globally_across_windows()
    {
        var pin = _pairing.OpenWindow()!;
        for (var i = 0; i < 3; i++) _pairing.TryPair(Wrong(pin), null);
        _pairing.CloseWindow();

        pin = _pairing.OpenWindow()!;
        _pairing.TryPair(Wrong(pin), null);
        Assert.Equal(PairOutcome.LockedOut, _pairing.TryPair(Wrong(pin), null).Outcome);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("abcdef")]
    public void Malformed_pins_count_as_failures(string? bad)
    {
        _pairing.OpenWindow();
        Assert.Equal(PairOutcome.WrongPin, _pairing.TryPair(bad, null).Outcome);
    }

    [Fact]
    public async Task Wrong_pin_over_websocket_reports_attempts_left()
    {
        await using var host = await TestHost.StartAsync();
        var pin = host.Pairing.OpenWindow()!;
        using var ws = await host.ConnectAsync();
        await Ws.SendAsync(ws, new { type = "pair", v = 1, pin = Wrong(pin) });
        var reply = await Ws.ReceiveAsync(ws);
        Assert.Equal("pairFailed", reply!.Value.GetProperty("type").GetString());
        Assert.Equal("WRONG_PIN", reply.Value.GetProperty("reason").GetString());
        Assert.Equal(4, reply.Value.GetProperty("attemptsLeft").GetInt32());
    }
}
