using DeckHost.Core.Server;

namespace DeckHost.Tests;

/// <summary>M1: WS-frame auth, unauthenticated rejection, single-session eviction, revocation.</summary>
public sealed class SessionTests : IAsyncLifetime
{
    private TestHost _host = null!;

    public async Task InitializeAsync() => _host = await TestHost.StartAsync(authTimeout: TimeSpan.FromMilliseconds(500));
    public async Task DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task Paired_device_authenticates_and_gets_snapshot_then_pings()
    {
        var (id, token) = await _host.PairAsync();
        using var ws = await _host.AuthenticateAsync(id, token);

        var snapshot = await Ws.ReceiveAsync(ws);
        Assert.Equal("snapshot", snapshot!.Value.GetProperty("type").GetString());
        Assert.Equal(_host.Server.BootId, snapshot.Value.GetProperty("bootId").GetGuid());
        Assert.Equal(0, snapshot.Value.GetProperty("seq").GetInt32());

        var ping = await Ws.ReceiveAsync(ws, skipPings: false);
        Assert.Equal("ping", ping!.Value.GetProperty("type").GetString());
        Assert.True(ping.Value.GetProperty("tHost").GetInt64() > 0);
    }

    [Fact]
    public async Task Debug_echo_returns_ack_then_result()
    {
        var (id, token) = await _host.PairAsync();
        using var ws = await _host.AuthenticateAsync(id, token);
        await Ws.ReceiveAsync(ws); // snapshot

        await Ws.SendAsync(ws, new { type = "action", actionId = "a1", id = "debug.echo", args = new { n = 7 } });
        var ack = await Ws.ReceiveAsync(ws);
        var result = await Ws.ReceiveAsync(ws);
        Assert.Equal("ack", ack!.Value.GetProperty("type").GetString());
        Assert.Equal("result", result!.Value.GetProperty("type").GetString());
        Assert.True(result.Value.GetProperty("ok").GetBoolean());
        Assert.Equal(7, result.Value.GetProperty("value").GetProperty("echo").GetProperty("n").GetInt32());
    }

    [Fact]
    public async Task Silent_socket_is_closed_after_auth_timeout()
    {
        using var ws = await _host.ConnectAsync();
        Assert.Equal(Protocol.Close.AuthTimeout, await Ws.ReceiveCloseAsync(ws));
    }

    [Fact]
    public async Task Wrong_token_is_rejected()
    {
        var (id, _) = await _host.PairAsync();
        using var ws = await _host.AuthenticateAsync(id, "not-the-token");
        Assert.Equal(Protocol.Close.AuthFailed, await Ws.ReceiveCloseAsync(ws));
    }

    [Fact]
    public async Task Unknown_device_is_rejected()
    {
        using var ws = await _host.AuthenticateAsync("nope", "nope");
        Assert.Equal(Protocol.Close.AuthFailed, await Ws.ReceiveCloseAsync(ws));
    }

    [Fact]
    public async Task Non_auth_first_frame_is_rejected()
    {
        using var ws = await _host.ConnectAsync();
        await Ws.SendAsync(ws, new { type = "action", actionId = "x", id = "debug.echo" });
        Assert.Equal(Protocol.Close.BadFrame, await Ws.ReceiveCloseAsync(ws));
    }

    [Fact]
    public async Task New_connection_evicts_the_previous_session()
    {
        var (id, token) = await _host.PairAsync();
        using var first = await _host.AuthenticateAsync(id, token);
        await Ws.ReceiveAsync(first);

        using var second = await _host.AuthenticateAsync(id, token);
        await Ws.ReceiveAsync(second);

        Assert.Equal(Protocol.Close.Replaced, await Ws.ReceiveCloseAsync(first));
        await Ws.SendAsync(second, new { type = "action", actionId = "a2", id = "debug.echo" });
        Assert.Equal("ack", (await Ws.ReceiveAsync(second))!.Value.GetProperty("type").GetString());
        Assert.Equal(1, _host.Server.SessionCount);
    }

    [Fact]
    public async Task Revocation_closes_the_live_session_and_kills_the_token()
    {
        var (id, token) = await _host.PairAsync();
        using var ws = await _host.AuthenticateAsync(id, token);
        await Ws.ReceiveAsync(ws);

        Assert.True(_host.Devices.Revoke(id));
        Assert.Equal(Protocol.Close.Revoked, await Ws.ReceiveCloseAsync(ws));

        using var again = await _host.AuthenticateAsync(id, token);
        Assert.Equal(Protocol.Close.AuthFailed, await Ws.ReceiveCloseAsync(again));
    }

    [Fact]
    public async Task Only_the_token_hash_is_stored()
    {
        var (_, token) = await _host.PairAsync();
        var file = await File.ReadAllTextAsync(Path.Combine(_host.Dir, "devices.json"));
        Assert.DoesNotContain(token, file);
    }
}
