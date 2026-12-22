using System.Buffers.Binary;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DeckHost.Tests;

/// <summary>The shipped tablet client (M4) as the real server serves it.</summary>
public sealed partial class ClientAssetTests : IAsyncLifetime
{
    private static readonly string WebRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
    private TestHost _host = null!;

    public async Task InitializeAsync() => _host = await TestHost.StartAsync(webRoot: WebRoot);
    public async Task DisposeAsync() => await _host.DisposeAsync();

    private async Task<HttpResponseMessage> Get(string path)
    {
        var r = await _host.Http.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("no-store", r.Headers.CacheControl?.ToString());
        return r;
    }

    [Fact]
    public async Task Index_is_the_tablet_app_with_kiosk_metadata_and_csp()
    {
        var r = await Get("/");
        Assert.Equal("text/html", r.Content.Headers.ContentType?.MediaType);
        Assert.Contains("script-src 'self'", r.Headers.GetValues("Content-Security-Policy").Single());
        var html = await r.Content.ReadAsStringAsync();
        Assert.Contains("<link rel=\"manifest\" href=\"manifest.json\">", html);
        Assert.Contains("<meta name=\"mobile-web-app-capable\" content=\"yes\">", html);
        Assert.Contains("type=\"tel\"", html);
        Assert.Contains(">DECK<", html);
        Assert.Contains(">MIXER<", html);
        Assert.Contains(">TOOLS<", html);
    }

    [Theory]
    [InlineData("index.html")]
    [InlineData("debug.html")]
    public void Pages_have_nothing_the_csp_would_block(string page)
    {
        var html = File.ReadAllText(Path.Combine(WebRoot, page));
        Assert.DoesNotMatch(InlineScript(), html);
        Assert.DoesNotMatch(InlineStyle(), html);
        Assert.DoesNotMatch(StyleAttribute(), html);
        Assert.DoesNotMatch(EventHandlerAttribute(), html);
        Assert.DoesNotContain("javascript:", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Every_asset_the_page_references_is_served()
    {
        var html = File.ReadAllText(Path.Combine(WebRoot, "index.html"));
        var refs = AssetRef().Matches(html).Select(m => m.Groups[1].Value).ToList();
        Assert.Contains("core.js", refs);
        Assert.Contains("app.js", refs);
        Assert.Contains("app.css", refs);
        foreach (var path in refs) await Get("/" + path);
    }

    [Fact]
    public async Task Service_worker_caches_nothing_and_only_handles_navigations()
    {
        var r = await Get("/sw.js");
        Assert.Contains("javascript", r.Content.Headers.ContentType?.MediaType);
        var js = await r.Content.ReadAsStringAsync();
        Assert.DoesNotContain("caches", js);
        Assert.DoesNotContain("cache.put", js, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("mode !== 'navigate'", js);
        Assert.Contains("WAITING FOR PC", js);
        Assert.Contains("content=\"3\"", js);   // retries every 3 seconds
    }

    [Fact]
    public async Task Manifest_is_standalone_landscape_with_real_png_icons()
    {
        var r = await Get("/manifest.json");
        using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        var m = doc.RootElement;
        Assert.Equal("standalone", m.GetProperty("display").GetString());
        Assert.Equal("landscape", m.GetProperty("orientation").GetString());
        Assert.Equal("/", m.GetProperty("start_url").GetString());

        foreach (var icon in m.GetProperty("icons").EnumerateArray())
        {
            var size = int.Parse(icon.GetProperty("sizes").GetString()!.Split('x')[0]);
            var png = await (await Get("/" + icon.GetProperty("src").GetString())).Content.ReadAsByteArrayAsync();
            Assert.Equal([0x89, (byte)'P', (byte)'N', (byte)'G'], png[..4]);
            Assert.Equal(size, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)));
            Assert.Equal(size, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4)));
        }
    }

    [Fact]
    public void Client_script_renders_dynamic_text_without_innerHTML()
    {
        foreach (var file in new[] { "app.js", "core.js", "debug.js" })
        {
            var js = File.ReadAllText(Path.Combine(WebRoot, file));
            Assert.DoesNotContain("innerHTML", js);
            Assert.DoesNotContain("outerHTML", js);
            Assert.DoesNotContain("insertAdjacentHTML", js);
            Assert.DoesNotContain("document.write", js);
            Assert.DoesNotContain("eval(", js);
        }
    }

    [Fact]
    public void Device_token_lives_only_in_the_websocket_auth_frame()
    {
        var js = File.ReadAllText(Path.Combine(WebRoot, "app.js"));
        Assert.DoesNotContain("?token", js);
        Assert.DoesNotContain("fetch(", js);
        Assert.DoesNotContain("XMLHttpRequest", js);
        Assert.Contains("type: 'auth', v: 1, deviceId: device.deviceId, token: device.token", js);
    }

    [GeneratedRegex(@"<script(?![^>]*\bsrc=)[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex InlineScript();

    [GeneratedRegex(@"<style[\s>]", RegexOptions.IgnoreCase)]
    private static partial Regex InlineStyle();

    [GeneratedRegex(@"\sstyle\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex StyleAttribute();

    [GeneratedRegex(@"\son[a-z]+\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex EventHandlerAttribute();

    [GeneratedRegex(@"(?:src|href)=""([^""#:]+)""")]
    private static partial Regex AssetRef();
}
