using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using DeckHost.Core.Security;
using DeckHost.Core.Server;
using Microsoft.Extensions.Time.Testing;

namespace DeckHost.Tests;

/// <summary>A real Kestrel DeckServer on an ephemeral loopback port with temp-dir stores.</summary>
public sealed class TestHost : IAsyncDisposable
{
    private TestHost(string dir, FakeTimeProvider time, DeviceStore devices, PairingService pairing, DeckServer server)
    {
        Dir = dir;
        Time = time;
        Devices = devices;
        Pairing = pairing;
        Server = server;
        Http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(Origin) };
    }

    public string Dir { get; }
    public FakeTimeProvider Time { get; }
    public DeviceStore Devices { get; }
    public PairingService Pairing { get; }
    public DeckServer Server { get; }
    public HttpClient Http { get; }
    public int Port => Server.Port;
    public string Origin => $"http://127.0.0.1:{Port}";
    public Uri WsUri => new($"ws://127.0.0.1:{Port}/ws");

    public static async Task<TestHost> StartAsync(TimeSpan? authTimeout = null)
    {
        var dir = TempDir.Create();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var devices = new DeviceStore(Path.Combine(dir, "devices.json"), time);
        var pairing = new PairingService(devices, time);
        var webRoot = Path.Combine(dir, "wwwroot");
        Directory.CreateDirectory(webRoot);
        await File.WriteAllTextAsync(Path.Combine(webRoot, "index.html"), "<!DOCTYPE html><title>t</title>");
        var server = await DeckServer.StartAsync(new DeckServerOptions
        {
            Port = 0,
            WebRoot = webRoot,
            AuthTimeout = authTimeout ?? TimeSpan.FromSeconds(2),
            PingInterval = TimeSpan.FromMilliseconds(200),
        }, devices, pairing);
        return new TestHost(dir, time, devices, pairing, server);
    }

    public async Task<ClientWebSocket> ConnectAsync(string? origin = "")
    {
        var ws = new ClientWebSocket();
        if (origin == "") origin = Origin;
        if (origin is not null) ws.Options.SetRequestHeader("Origin", origin);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await ws.ConnectAsync(WsUri, cts.Token);
        return ws;
    }

    public async Task<(string DeviceId, string Token)> PairAsync(string name = "Test tablet")
    {
        var pin = Pairing.OpenWindow() ?? throw new InvalidOperationException("pairing locked");
        using var ws = await ConnectAsync();
        await Ws.SendAsync(ws, new { type = "pair", v = 1, pin, name });
        var reply = await Ws.ReceiveAsync(ws) ?? throw new InvalidOperationException("no pair reply");
        Assert.Equal("paired", reply.GetProperty("type").GetString());
        return (reply.GetProperty("deviceId").GetString()!, reply.GetProperty("token").GetString()!);
    }

    public async Task<ClientWebSocket> AuthenticateAsync(string deviceId, string token)
    {
        var ws = await ConnectAsync();
        await Ws.SendAsync(ws, new { type = "auth", v = 1, deviceId, token });
        return ws;
    }

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        await Server.DisposeAsync();
        TempDir.Delete(Dir);
    }
}

public static class Ws
{
    public static Task SendAsync(ClientWebSocket ws, object message) =>
        ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, true, CancellationToken.None);

    /// <summary>Next non-ping message, or null when the server closed the socket.</summary>
    public static async Task<JsonElement?> ReceiveAsync(ClientWebSocket ws, bool skipPings = true, int timeoutMs = 5000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        var buffer = new byte[16 * 1024];
        while (true)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult r;
            do
            {
                r = await ws.ReceiveAsync(buffer, cts.Token);
                if (r.MessageType == WebSocketMessageType.Close) return null;
                ms.Write(buffer, 0, r.Count);
            } while (!r.EndOfMessage);

            var doc = JsonDocument.Parse(Encoding.UTF8.GetString(ms.ToArray()));
            var root = doc.RootElement.Clone();
            if (skipPings && root.GetProperty("type").GetString() == "ping") continue;
            return root;
        }
    }

    /// <summary>Reads until the server closes the socket and returns its close code.</summary>
    public static async Task<int?> ReceiveCloseAsync(ClientWebSocket ws, int timeoutMs = 5000)
    {
        while (await ReceiveAsync(ws, timeoutMs: timeoutMs) is not null) { }
        return (int?)ws.CloseStatus;
    }
}

public static class TempDir
{
    public static string Create()
    {
        var dir = Path.Combine(Path.GetTempPath(), "deckhost-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static void Delete(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

public static class Eventually
{
    public static async Task TrueAsync(Func<bool> condition, int timeoutMs = 5000, string? because = null)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(25);
        }
        Assert.True(condition(), because ?? "condition not met in time");
    }
}
