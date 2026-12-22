using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using DeckHost.Core.Input;
using DeckHost.Core.Plugins;
using DeckHost.Core.Plugins.BuiltIn;
using DeckHost.Core.Security;
using DeckHost.Core.Server;
using Microsoft.Extensions.Time.Testing;

namespace DeckHost.Tests;

/// <summary>A real Kestrel DeckServer on an ephemeral loopback port with temp-dir stores.</summary>
public sealed class TestHost : IAsyncDisposable
{
    private TestHost(string dir, FakeTimeProvider time, DeviceStore devices, PairingService pairing, DeckServer server,
        DeckRuntime runtime, TestPlugin plugin, ToggleProbe secureDesktop)
    {
        Dir = dir;
        Time = time;
        Devices = devices;
        Pairing = pairing;
        Server = server;
        Runtime = runtime;
        Plugin = plugin;
        SecureDesktop = secureDesktop;
        Http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(Origin) };
    }

    public string Dir { get; }
    public FakeTimeProvider Time { get; }
    public DeviceStore Devices { get; }
    public PairingService Pairing { get; }
    public DeckServer Server { get; private set; }
    private string _webRoot = "";
    private TimeSpan _authTimeout;
    private bool _serverDown;

    /// <summary>Simulates the PC going away: the listener and every session close.</summary>
    public async Task StopServerAsync()
    {
        await Server.DisposeAsync();
        _serverDown = true;
    }

    /// <summary>The same host process (same bootId, same ring buffer) listening again on the same port.</summary>
    public async Task RestartServerAsync()
    {
        var port = Server.Port;
        Server = await DeckServer.StartAsync(new DeckServerOptions
        {
            Port = port,
            WebRoot = _webRoot,
            AuthTimeout = _authTimeout,
            PingInterval = TimeSpan.FromMilliseconds(200),
        }, Devices, Pairing, Runtime);
        _serverDown = false;
    }
    public DeckRuntime Runtime { get; }
    public TestPlugin Plugin { get; }
    public ToggleProbe SecureDesktop { get; }
    /// <summary>Host clock in ms, as a well-behaved client would estimate it from pings.</summary>
    public long Now => Time.GetUtcNow().ToUnixTimeMilliseconds();
    public HttpClient Http { get; }
    public int Port => Server.Port;
    public string Origin => $"http://127.0.0.1:{Port}";
    public Uri WsUri => new($"ws://127.0.0.1:{Port}/ws");

    public static async Task<TestHost> StartAsync(TimeSpan? authTimeout = null, TimeSpan? actionTimeout = null,
        Action<DeckRuntime>? addPlugins = null, IInjectionGuard? injection = null, string? webRoot = null)
    {
        var dir = TempDir.Create();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var devices = new DeviceStore(Path.Combine(dir, "devices.json"), time);
        var pairing = new PairingService(devices, time);
        var probe = new ToggleProbe();
        var runtime = new DeckRuntime(new DeckRuntimeOptions
        {
            Time = time,
            Lock = new WorkstationLock(() => probe.Value),
            ActionTimeout = actionTimeout ?? TimeSpan.FromSeconds(4.5),
            InjectionGuard = injection,
        });
        var plugin = new TestPlugin();
        runtime.Registry.Add(plugin);
        runtime.Registry.Add(new DebugPlugin());
        addPlugins?.Invoke(runtime);

        if (webRoot is null)
        {
            webRoot = Path.Combine(dir, "wwwroot");
            Directory.CreateDirectory(webRoot);
            await File.WriteAllTextAsync(Path.Combine(webRoot, "index.html"), "<!DOCTYPE html><title>t</title>");
        }
        var server = await DeckServer.StartAsync(new DeckServerOptions
        {
            Port = 0,
            WebRoot = webRoot,
            AuthTimeout = authTimeout ?? TimeSpan.FromSeconds(2),
            PingInterval = TimeSpan.FromMilliseconds(200),
        }, devices, pairing, runtime);
        return new TestHost(dir, time, devices, pairing, server, runtime, plugin, probe)
        {
            _webRoot = webRoot,
            _authTimeout = authTimeout ?? TimeSpan.FromSeconds(2),
        };
    }

    /// <summary>Pair + authenticate + read the snapshot.</summary>
    public async Task<(ClientWebSocket Ws, JsonElement Snapshot, string DeviceId, string Token)> ConnectPairedAsync()
    {
        var (id, token) = await PairAsync();
        var ws = await AuthenticateAsync(id, token);
        var snapshot = await Ws.ReceiveAsync(ws) ?? throw new InvalidOperationException("no snapshot");
        Assert.Equal("snapshot", snapshot.GetProperty("type").GetString());
        return (ws, snapshot, id, token);
    }

    public Task SendActionAsync(ClientWebSocket ws, string actionId, string id, long? t = null, string? confirmNonce = null) =>
        Ws.SendAsync(ws, new { type = "action", actionId, id, t = t ?? Now, confirmNonce });

    /// <summary>Next message of the given type (skipping pings, deltas and other types).</summary>
    public static async Task<JsonElement> NextAsync(ClientWebSocket ws, string type, string? actionId = null, int timeoutMs = 6000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            var left = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
            if (left <= 0) throw new TimeoutException($"no '{type}' message");
            var m = await Ws.ReceiveAsync(ws, timeoutMs: left) ?? throw new InvalidOperationException("socket closed");
            if (m.GetProperty("type").GetString() != type) continue;
            if (actionId is not null && m.GetProperty("actionId").GetString() != actionId) continue;
            return m;
        }
    }

    /// <summary>Sends an action and returns its result message.</summary>
    public async Task<JsonElement> RunAsync(ClientWebSocket ws, string id, long? t = null, string? confirmNonce = null)
    {
        var actionId = Guid.NewGuid().ToString("N");
        await SendActionAsync(ws, actionId, id, t, confirmNonce);
        return await NextAsync(ws, "result", actionId);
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
        if (!_serverDown) await Server.DisposeAsync();
        Runtime.Dispose();
        TempDir.Delete(Dir);
    }
}

public sealed class ToggleProbe
{
    public volatile bool Value;
}

/// <summary>Actions with controllable behaviour for pipeline tests.</summary>
public sealed class TestPlugin : DeckPluginBase, IInjectingPlugin
{
    /// <summary>test.inject sends these strokes through the captured target.</summary>
    public static readonly IReadOnlyList<KeyStroke> InjectStrokes = KeyChord.Parse("Ctrl+Shift+M").Strokes();

    /// <summary>Runs before the target is used, e.g. to simulate a focus change while the action was queued.</summary>
    public Action? BeforeInject { get; set; }

    public async Task<ActionResult> ExecuteAsync(string actionId, JsonElement? args, InjectionTarget target, CancellationToken ct)
    {
        await Task.Yield();
        BeforeInject?.Invoke();
        var refused = target.Send(InjectStrokes);
        if (refused is not null) return ActionResult.Fail(refused);
        Interlocked.Increment(ref _count);
        return ActionResult.Success(new { hwnd = (long)target.Hwnd });
    }

    private int _count;
    public int Count => Volatile.Read(ref _count);

    public override PluginManifest Manifest { get; } = new("test", "Test");
    public override IReadOnlyList<string> StateTopics { get; } = ["test"];
    public override IReadOnlyList<DeckActionInfo> Actions { get; } =
    [
        new("test.count", "Count"),
        new("test.slow", "Slow"),
        new("test.hang", "Hang"),
        new("test.throws", "Throws"),
        new("test.confirm", "Confirm", RequiresConfirm: true),
        new("test.confirm2", "Confirm 2", RequiresConfirm: true),
        new("test.lockedOk", "Locked OK", Idempotent: true, AllowedWhenLocked: true),
        new("test.inject", "Inject", RequiresInjection: true),
    ];

    public void Set(object state) => Publish("test", state);

    public override async Task<ActionResult> ExecuteAsync(string actionId, JsonElement? args, CancellationToken ct)
    {
        switch (actionId)
        {
            case "test.slow":
                await Task.Delay(1500, CancellationToken.None);
                break;
            case "test.hang":
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                break;
            case "test.throws":
                throw new InvalidOperationException("boom");
        }
        Interlocked.Increment(ref _count);
        return ActionResult.Success(new { count = Count });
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
