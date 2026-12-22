using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using DeckHost.Core.Plugins;

namespace DeckHost.Core.Server;

/// <summary>
/// One authenticated tablet connection. Outbound messages go through a single ordered queue drained by
/// one writer, so snapshot → deltas → acks/results reach the tablet in exactly the order they were queued.
/// A tablet that can't keep up (queue full) is disconnected; it reconnects and resyncs.
/// </summary>
internal sealed class DeviceSession : IStateSubscriber
{
    private const int QueueCapacity = 512;
    private const int TooSlow = 4508;

    private readonly Channel<object> _out = Channel.CreateBounded<object>(
        new BoundedChannelOptions(QueueCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _writer;
    private int _closed;

    public DeviceSession(string deviceId, WebSocket socket)
    {
        DeviceId = deviceId;
        Socket = socket;
        _writer = Task.Run(WriteLoopAsync);
    }

    public string DeviceId { get; }
    public WebSocket Socket { get; }
    public CancellationToken Closing => _cts.Token;

    public void Send(object message)
    {
        if (Volatile.Read(ref _closed) != 0) return;
        if (!_out.Writer.TryWrite(message)) _ = CloseAsync(TooSlow, "Client too slow");
    }

    private async Task WriteLoopAsync()
    {
        await foreach (var message in _out.Reader.ReadAllAsync())
        {
            if (Socket.State != WebSocketState.Open) continue;
            try
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(message, Protocol.Json);
                await Socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
            }
            catch (WebSocketException) { }
            catch (ObjectDisposedException) { }
        }
    }

    public async Task CloseAsync(int code, string reason)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _cts.Cancel();
        _out.Writer.TryComplete();
        await Task.WhenAny(_writer, Task.Delay(TimeSpan.FromSeconds(1)));
        try
        {
            if (Socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await Socket.CloseOutputAsync((WebSocketCloseStatus)code, reason, timeout.Token);
            }
        }
        catch (WebSocketException) { }
        catch (OperationCanceledException) { Socket.Abort(); }
        catch (ObjectDisposedException) { }
    }
}

/// <summary>At most one live session per device (SPEC §2): a new connection closes the previous one.</summary>
internal sealed class SessionManager
{
    private readonly object _gate = new();
    private readonly Dictionary<string, DeviceSession> _sessions = new(StringComparer.Ordinal);

    public int Count { get { lock (_gate) return _sessions.Count; } }

    public async Task RegisterAsync(DeviceSession session)
    {
        DeviceSession? previous;
        lock (_gate)
        {
            _sessions.TryGetValue(session.DeviceId, out previous);
            _sessions[session.DeviceId] = session;
        }
        if (previous is not null) await previous.CloseAsync(Protocol.Close.Replaced, "Replaced by a newer connection");
    }

    public void Unregister(DeviceSession session)
    {
        lock (_gate)
        {
            if (_sessions.TryGetValue(session.DeviceId, out var current) && ReferenceEquals(current, session))
                _sessions.Remove(session.DeviceId);
        }
    }

    public async Task CloseDeviceAsync(string deviceId, int code, string reason)
    {
        DeviceSession? session;
        lock (_gate) _sessions.Remove(deviceId, out session);
        if (session is not null) await session.CloseAsync(code, reason);
    }

    public async Task CloseAllAsync(int code, string reason)
    {
        DeviceSession[] all;
        lock (_gate)
        {
            all = _sessions.Values.ToArray();
            _sessions.Clear();
        }
        await Task.WhenAll(all.Select(s => s.CloseAsync(code, reason)));
    }
}

internal static class WebSocketText
{
    public enum Status { Ok, Closed, TooLarge, NotText }

    /// <summary>Reads one complete text message up to <paramref name="maxBytes"/>.</summary>
    public static async Task<(Status Status, string? Text)> ReceiveAsync(WebSocket ws, int maxBytes, CancellationToken ct)
    {
        var buffer = new byte[Math.Min(maxBytes, 4096)];
        using var ms = new MemoryStream();
        while (true)
        {
            ValueWebSocketReceiveResult r;
            try
            {
                r = await ws.ReceiveAsync(buffer.AsMemory(), ct);
            }
            catch (WebSocketException) { return (Status.Closed, null); }
            if (r.MessageType == WebSocketMessageType.Close) return (Status.Closed, null);
            if (r.MessageType != WebSocketMessageType.Text) return (Status.NotText, null);
            if (ms.Length + r.Count > maxBytes) return (Status.TooLarge, null);
            ms.Write(buffer, 0, r.Count);
            if (r.EndOfMessage) return (Status.Ok, Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length));
        }
    }
}
