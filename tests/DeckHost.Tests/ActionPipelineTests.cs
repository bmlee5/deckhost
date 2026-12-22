using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using DeckHost.Core.Plugins;

namespace DeckHost.Tests;

/// <summary>M2: split ack/result, staleness TTL, dedupe, errors and timeouts.</summary>
public sealed class ActionPipelineTests : IAsyncLifetime
{
    private TestHost _host = null!;
    private ClientWebSocket _ws = null!;

    public async Task InitializeAsync()
    {
        _host = await TestHost.StartAsync(actionTimeout: TimeSpan.FromSeconds(1));
        (_ws, _, _, _) = await _host.ConnectPairedAsync();
    }

    public async Task DisposeAsync()
    {
        _ws.Dispose();
        await _host.DisposeAsync();
    }

    private static string? Code(JsonElement result) =>
        result.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;

    [Fact]
    public async Task Slow_action_acks_under_400ms_and_results_within_5s()
    {
        await using var host = await TestHost.StartAsync(); // default 4.5s host timeout
        var (ws, _, _, _) = await host.ConnectPairedAsync();
        using var _ = ws;

        var sw = Stopwatch.StartNew();
        await host.SendActionAsync(ws, "slow-1", "test.slow");
        await TestHost.NextAsync(ws, "ack", "slow-1");
        var ackMs = sw.ElapsedMilliseconds;
        var result = await TestHost.NextAsync(ws, "result", "slow-1");
        var resultMs = sw.ElapsedMilliseconds;

        Assert.True(ackMs < 400, $"ack took {ackMs}ms");
        Assert.True(resultMs is >= 1400 and <= 5000, $"result took {resultMs}ms");
        Assert.True(result.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task Hung_action_still_gets_a_timeout_result()
    {
        var sw = Stopwatch.StartNew();
        var result = await _host.RunAsync(_ws, "test.hang");
        Assert.Equal(ResultCodes.Timeout, Code(result));
        Assert.InRange(sw.ElapsedMilliseconds, 900, 3000);
    }

    [Theory]
    [InlineData(-1500)]
    [InlineData(+1500)]
    public async Task Stale_or_future_stamped_action_is_refused(int skewMs)
    {
        var result = await _host.RunAsync(_ws, "test.count", t: _host.Now + skewMs);
        Assert.Equal(ResultCodes.Stale, Code(result));
        Assert.Equal(0, _host.Plugin.Count);
    }

    [Fact]
    public async Task Action_within_ttl_runs()
    {
        var result = await _host.RunAsync(_ws, "test.count", t: _host.Now - 800);
        Assert.True(result.GetProperty("ok").GetBoolean());
        Assert.Equal(1, _host.Plugin.Count);
    }

    [Fact]
    public async Task Unstamped_action_is_refused()
    {
        await Ws.SendAsync(_ws, new { type = "action", actionId = "no-t", id = "test.count" });
        var result = await TestHost.NextAsync(_ws, "result", "no-t");
        Assert.Equal(ResultCodes.Stale, Code(result));
    }

    [Fact]
    public async Task Unknown_action_is_refused()
    {
        var result = await _host.RunAsync(_ws, "nope.nothing");
        Assert.Equal(ResultCodes.UnknownAction, Code(result));
    }

    [Fact]
    public async Task Duplicate_action_id_executes_once_and_replays_the_result()
    {
        await _host.SendActionAsync(_ws, "dup-1", "test.count");
        var first = await TestHost.NextAsync(_ws, "result", "dup-1");
        await _host.SendActionAsync(_ws, "dup-1", "test.count");
        await TestHost.NextAsync(_ws, "ack", "dup-1");
        var second = await TestHost.NextAsync(_ws, "result", "dup-1");

        Assert.Equal(1, _host.Plugin.Count);
        Assert.Equal(first.GetRawText(), second.GetRawText());
    }

    [Fact]
    public async Task Plugin_exception_becomes_an_error_result()
    {
        var result = await _host.RunAsync(_ws, "test.throws");
        Assert.Equal(ResultCodes.Error, Code(result));
    }
}

/// <summary>M2: host-enforced two-step confirmation with one-time nonces.</summary>
public sealed class ConfirmNonceTests : IAsyncLifetime
{
    private TestHost _host = null!;
    private ClientWebSocket _ws = null!;

    public async Task InitializeAsync()
    {
        _host = await TestHost.StartAsync();
        (_ws, _, _, _) = await _host.ConnectPairedAsync();
    }

    public async Task DisposeAsync()
    {
        _ws.Dispose();
        await _host.DisposeAsync();
    }

    private async Task<string> FirstTapAsync(ClientWebSocket ws, string id = "test.confirm")
    {
        var r = await _host.RunAsync(ws, id);
        Assert.Equal(ResultCodes.ConfirmRequired, r.GetProperty("code").GetString());
        Assert.Equal(3000, r.GetProperty("confirmExpiresInMs").GetInt32());
        return r.GetProperty("confirmNonce").GetString()!;
    }

    private async Task<string?> SecondTapAsync(ClientWebSocket ws, string nonce, string id = "test.confirm")
    {
        var r = await _host.RunAsync(ws, id, confirmNonce: nonce);
        return r.GetProperty("ok").GetBoolean() ? null : r.GetProperty("code").GetString();
    }

    [Fact]
    public async Task First_tap_only_issues_a_nonce_second_tap_runs()
    {
        var nonce = await FirstTapAsync(_ws);
        Assert.Equal(0, _host.Plugin.Count);
        _host.Time.Advance(TimeSpan.FromMilliseconds(400));
        Assert.Null(await SecondTapAsync(_ws, nonce));
        Assert.Equal(1, _host.Plugin.Count);
    }

    [Fact]
    public async Task Replayed_nonce_is_rejected()
    {
        var nonce = await FirstTapAsync(_ws);
        _host.Time.Advance(TimeSpan.FromMilliseconds(400));
        Assert.Null(await SecondTapAsync(_ws, nonce));
        Assert.Equal(ResultCodes.ConfirmInvalid, await SecondTapAsync(_ws, nonce));
        Assert.Equal(1, _host.Plugin.Count);
    }

    [Fact]
    public async Task Expired_nonce_is_rejected()
    {
        var nonce = await FirstTapAsync(_ws);
        _host.Time.Advance(TimeSpan.FromSeconds(3.1));
        Assert.Equal(ResultCodes.ConfirmInvalid, await SecondTapAsync(_ws, nonce));
        Assert.Equal(0, _host.Plugin.Count);
    }

    [Fact]
    public async Task Ghost_double_tap_under_200ms_is_refused_but_keeps_the_nonce()
    {
        var nonce = await FirstTapAsync(_ws);
        _host.Time.Advance(TimeSpan.FromMilliseconds(50));
        Assert.Equal(ResultCodes.ConfirmTooFast, await SecondTapAsync(_ws, nonce));
        _host.Time.Advance(TimeSpan.FromMilliseconds(300));
        Assert.Null(await SecondTapAsync(_ws, nonce));
        Assert.Equal(1, _host.Plugin.Count);
    }

    [Fact]
    public async Task Nonce_is_bound_to_its_action()
    {
        var nonce = await FirstTapAsync(_ws, "test.confirm");
        _host.Time.Advance(TimeSpan.FromMilliseconds(400));
        Assert.Equal(ResultCodes.ConfirmInvalid, await SecondTapAsync(_ws, nonce, "test.confirm2"));
        Assert.Equal(0, _host.Plugin.Count);
    }

    [Fact]
    public async Task Nonce_is_bound_to_its_device()
    {
        var nonce = await FirstTapAsync(_ws);
        var (other, _, _, _) = await _host.ConnectPairedAsync(); // second paired tablet
        using var _ = other;
        _host.Time.Advance(TimeSpan.FromMilliseconds(400));
        Assert.Equal(ResultCodes.ConfirmInvalid, await SecondTapAsync(other, nonce));
        Assert.Equal(0, _host.Plugin.Count);
    }
}

/// <summary>M2: locked-PC split policy.</summary>
public sealed class LockedPcTests : IAsyncLifetime
{
    private TestHost _host = null!;
    private ClientWebSocket _ws = null!;

    public async Task InitializeAsync()
    {
        _host = await TestHost.StartAsync();
        (_ws, _, _, _) = await _host.ConnectPairedAsync();
    }

    public async Task DisposeAsync()
    {
        _ws.Dispose();
        await _host.DisposeAsync();
    }

    [Fact]
    public async Task Locked_session_blocks_normal_actions_and_allows_locked_ok_ones()
    {
        _host.Runtime.Lock.SetSessionLocked(true);

        var delta = await TestHost.NextAsync(_ws, "delta");
        Assert.Equal("host", delta.GetProperty("topic").GetString());
        Assert.True(delta.GetProperty("state").GetProperty("locked").GetBoolean());

        Assert.Equal(ResultCodes.PcLocked, (await _host.RunAsync(_ws, "test.count")).GetProperty("code").GetString());
        Assert.Equal(ResultCodes.PcLocked, (await _host.RunAsync(_ws, "test.confirm")).GetProperty("code").GetString());
        Assert.True((await _host.RunAsync(_ws, "test.lockedOk")).GetProperty("ok").GetBoolean());

        _host.Runtime.Lock.SetSessionLocked(false);
        Assert.True((await _host.RunAsync(_ws, "test.count")).GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task Secure_desktop_counts_as_locked()
    {
        _host.SecureDesktop.Value = true;
        Assert.Equal(ResultCodes.PcLocked, (await _host.RunAsync(_ws, "test.count")).GetProperty("code").GetString());
        Assert.Equal(0, _host.Plugin.Count);
    }
}

/// <summary>M2: ring buffer lets reconnecting clients resolve taps; a host restart (new bootId) can't.</summary>
public sealed class RingBufferTests
{
    private static async Task<JsonElement> QueryAsync(ClientWebSocket ws, params string[] ids)
    {
        await Ws.SendAsync(ws, new { type = "query", actionIds = ids });
        return await TestHost.NextAsync(ws, "queryResult");
    }

    private static string Status(JsonElement query, int i = 0) =>
        query.GetProperty("items")[i].GetProperty("status").GetString()!;

    [Fact]
    public async Task Result_lost_with_the_socket_is_recovered_after_reconnect()
    {
        await using var host = await TestHost.StartAsync();
        var (ws, _, id, token) = await host.ConnectPairedAsync();

        await host.SendActionAsync(ws, "lost-1", "test.slow");
        await TestHost.NextAsync(ws, "ack", "lost-1");
        ws.Abort(); // USB blip: the result will have nowhere to go
        ws.Dispose();

        using var again = await host.AuthenticateAsync(id, token);
        var snapshot = await TestHost.NextAsync(again, "snapshot");
        Assert.Equal(host.Server.BootId, snapshot.GetProperty("bootId").GetGuid());
        Assert.Equal("pending", Status(await QueryAsync(again, "lost-1")));

        await Eventually.TrueAsync(() => host.Plugin.Count == 1, 4000);
        var done = await QueryAsync(again, "lost-1");
        Assert.Equal("done", Status(done));
        Assert.True(done.GetProperty("items")[0].GetProperty("result").GetProperty("ok").GetBoolean());

        // Resending the same actionId must not run it again.
        await host.SendActionAsync(again, "lost-1", "test.slow");
        await TestHost.NextAsync(again, "result", "lost-1");
        Assert.Equal(1, host.Plugin.Count);
    }

    [Fact]
    public async Task New_boot_does_not_know_old_action_ids()
    {
        string bootA;
        await using (var a = await TestHost.StartAsync())
        {
            var (ws, snap, _, _) = await a.ConnectPairedAsync();
            using var _ = ws;
            bootA = snap.GetProperty("bootId").GetString()!;
            await a.RunAsync(ws, "test.count");
        }

        await using var b = await TestHost.StartAsync();
        var (ws2, snap2, _, _) = await b.ConnectPairedAsync();
        using var __ = ws2;
        Assert.NotEqual(bootA, snap2.GetProperty("bootId").GetString());
        var q = await QueryAsync(ws2, "anything-from-before");
        Assert.Equal("unknown", Status(q));
        Assert.Equal(snap2.GetProperty("bootId").GetString(), q.GetProperty("bootId").GetString());
    }

    [Fact]
    public async Task Ring_keeps_only_the_last_20_actions()
    {
        await using var host = await TestHost.StartAsync();
        var (ws, _, _, _) = await host.ConnectPairedAsync();
        using var _ = ws;
        for (var i = 0; i < 25; i++)
        {
            await host.SendActionAsync(ws, $"r{i}", "test.count");
            await TestHost.NextAsync(ws, "result", $"r{i}");
        }
        var q = await QueryAsync(ws, "r0", "r4", "r5", "r24");
        Assert.Equal("unknown", Status(q, 0));
        Assert.Equal("unknown", Status(q, 1));
        Assert.Equal("done", Status(q, 2));
        Assert.Equal("done", Status(q, 3));
    }
}

/// <summary>M2: snapshot + gap-free seq deltas + resync.</summary>
public sealed class StateSyncTests
{
    [Fact]
    public async Task Deltas_follow_the_snapshot_seq_without_gaps_and_resync_returns_current_state()
    {
        await using var host = await TestHost.StartAsync();
        var (ws, snapshot, _, _) = await host.ConnectPairedAsync();
        using var _ = ws;
        var seq = snapshot.GetProperty("seq").GetInt64();

        host.Plugin.Set(new { n = 1 });
        host.Plugin.Set(new { n = 2 });
        host.Plugin.Set(new { n = 2 }); // unchanged: no delta

        var d1 = await TestHost.NextAsync(ws, "delta");
        var d2 = await TestHost.NextAsync(ws, "delta");
        Assert.Equal(seq + 1, d1.GetProperty("seq").GetInt64());
        Assert.Equal(seq + 2, d2.GetProperty("seq").GetInt64());
        Assert.Equal(2, d2.GetProperty("state").GetProperty("n").GetInt32());

        await Ws.SendAsync(ws, new { type = "resync" });
        var resync = await TestHost.NextAsync(ws, "snapshot");
        Assert.Equal(seq + 2, resync.GetProperty("seq").GetInt64());
        Assert.Equal(2, resync.GetProperty("state").GetProperty("test").GetProperty("n").GetInt32());
    }

    [Fact]
    public async Task Catalog_lists_actions_with_their_flags()
    {
        await using var host = await TestHost.StartAsync();
        var (ws, snapshot, _, _) = await host.ConnectPairedAsync();
        using var _ = ws;
        var catalog = snapshot.GetProperty("state").GetProperty("catalog").EnumerateArray().ToList();
        var confirm = catalog.Single(a => a.GetProperty("id").GetString() == "test.confirm");
        Assert.True(confirm.GetProperty("requiresConfirm").GetBoolean());
        Assert.False(confirm.GetProperty("allowedWhenLocked").GetBoolean());
    }
}
