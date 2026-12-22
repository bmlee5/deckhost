using System.Net;
using System.Net.WebSockets;

namespace DeckHost.Tests;

/// <summary>M1: Host/Origin gate, canonical redirect, and "tokens never in headers or query strings".</summary>
public sealed class HostOriginTests : IAsyncLifetime
{
    private TestHost _host = null!;

    public async Task InitializeAsync() => _host = await TestHost.StartAsync();
    public async Task DisposeAsync() => await _host.DisposeAsync();

    [Theory]
    [InlineData("evil.example")]
    [InlineData("attacker.example:{port}")]   // DNS rebinding: attacker name resolving to 127.0.0.1
    [InlineData("192.168.1.10:{port}")]
    [InlineData("127.0.0.1:1")]
    public async Task Foreign_host_is_rejected(string host)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/index.html");
        req.Headers.Host = host.Replace("{port}", _host.Port.ToString());
        using var res = await _host.Http.SendAsync(req);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("[::1]")]
    public async Task Loopback_alias_redirects_to_canonical_origin(string name)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/debug.html");
        req.Headers.Host = $"{name}:{_host.Port}";
        using var res = await _host.Http.SendAsync(req);
        Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
        Assert.Equal($"{_host.Origin}/debug.html", res.Headers.Location!.ToString());
    }

    [Fact]
    public async Task Foreign_origin_is_rejected()
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/index.html");
        req.Headers.Add("Origin", "https://evil.example");
        using var res = await _host.Http.SendAsync(req);
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    [Theory]
    [InlineData("/ws?token=abc")]
    [InlineData("/index.html?token=abc")]
    [InlineData("/index.html?deviceToken=abc")]
    public async Task Query_string_token_is_rejected(string path)
    {
        using var res = await _host.Http.GetAsync(path);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Theory]
    [InlineData("Authorization", "Bearer abc")]
    [InlineData("X-DeckHost-Token", "abc")]
    public async Task Header_token_is_rejected(string header, string value)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/index.html");
        req.Headers.TryAddWithoutValidation(header, value);
        using var res = await _host.Http.SendAsync(req);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Static_files_are_no_store_with_csp()
    {
        using var res = await _host.Http.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.True(res.Headers.CacheControl!.NoStore);
        Assert.Contains("default-src 'self'", res.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("DENY", res.Headers.GetValues("X-Frame-Options").Single());
    }

    [Fact]
    public async Task Non_get_methods_are_rejected()
    {
        using var res = await _host.Http.PostAsync("/index.html", new StringContent("x"));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, res.StatusCode);
    }

    [Fact]
    public async Task WebSocket_with_foreign_origin_is_refused()
    {
        await Assert.ThrowsAsync<WebSocketException>(() => _host.ConnectAsync("https://evil.example"));
    }

    [Fact]
    public async Task WebSocket_without_origin_is_refused()
    {
        await Assert.ThrowsAsync<WebSocketException>(() => _host.ConnectAsync(origin: null));
    }
}
