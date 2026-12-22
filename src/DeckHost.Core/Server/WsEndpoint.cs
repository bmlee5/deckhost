using System.Net.WebSockets;
using System.Text.Json;
using DeckHost.Core.Plugins;
using DeckHost.Core.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace DeckHost.Core.Server;

/// <summary>
/// /ws: the first frame must be either "auth" (deviceId + token) or "pair" (PIN) within the auth timeout.
/// Tokens travel only in that frame (SPEC §2). Never log frame contents: they may hold tokens or PINs.
/// After auth the client may send: action, resync, query.
/// </summary>
internal sealed class WsEndpoint(
    DeviceStore devices,
    PairingService pairing,
    SessionManager sessions,
    DeckRuntime runtime,
    DeckServerOptions options,
    ILogger logger)
{
    private const int MaxAuthFrameBytes = 2048;
    private const int MaxFrameBytes = 16 * 1024;

    public async Task HandleAsync(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest)
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        var first = await ReceiveFirstFrameAsync(ws, ctx.RequestAborted);
        if (first is null) return;

        switch (first.Type)
        {
            case "pair":
                await HandlePairAsync(ws, first);
                return;
            case "auth":
                var device = first.V == Protocol.Version ? devices.Authenticate(first.DeviceId, first.Token) : null;
                if (device is null)
                {
                    logger.LogWarning("WebSocket auth rejected");
                    await CloseAsync(ws, Protocol.Close.AuthFailed, "Authentication failed");
                    return;
                }
                await RunSessionAsync(new DeviceSession(device.Id, ws), device);
                return;
            default:
                await CloseAsync(ws, Protocol.Close.BadFrame, "First frame must be auth or pair");
                return;
        }
    }

    private async Task<ClientFrame?> ReceiveFirstFrameAsync(WebSocket ws, CancellationToken aborted)
    {
        var receive = WebSocketText.ReceiveAsync(ws, MaxAuthFrameBytes, aborted);
        var winner = await Task.WhenAny(receive, Task.Delay(options.AuthTimeout, aborted));
        if (winner != receive)
        {
            await CloseAsync(ws, Protocol.Close.AuthTimeout, "Auth timeout");
            return null;
        }

        var (status, text) = await receive;
        if (status != WebSocketText.Status.Ok)
        {
            await CloseAsync(ws, Protocol.Close.BadFrame, "Bad auth frame");
            return null;
        }
        var frame = Parse(text!);
        if (frame is null) await CloseAsync(ws, Protocol.Close.BadFrame, "Bad auth frame");
        return frame;
    }

    private async Task HandlePairAsync(WebSocket ws, ClientFrame frame)
    {
        var result = pairing.TryPair(frame.Pin, frame.Name);
        object reply = result.Outcome switch
        {
            PairOutcome.Paired => new { type = "paired", v = Protocol.Version, deviceId = result.Device!.Id, token = result.Token },
            PairOutcome.WrongPin => new { type = "pairFailed", reason = "WRONG_PIN", attemptsLeft = result.AttemptsLeft },
            PairOutcome.LockedOut => new { type = "pairFailed", reason = "LOCKED_OUT", lockedUntil = result.LockedUntil },
            _ => (object)new { type = "pairFailed", reason = "PAIRING_CLOSED" },
        };
        logger.LogInformation("Pairing attempt: {Outcome}", result.Outcome);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(reply, Protocol.Json);
        try { await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None); }
        catch (WebSocketException) { return; }
        await CloseAsync(ws, Protocol.Close.PairingDone, "Pairing finished");
    }

    private async Task RunSessionAsync(DeviceSession session, PairedDevice device)
    {
        await sessions.RegisterAsync(session);
        runtime.Hub.Subscribe(session); // queues the snapshot, then live deltas
        logger.LogInformation("Device session started ({Device})", device.Name);
        using var pingStop = CancellationTokenSource.CreateLinkedTokenSource(session.Closing);
        var pingLoop = PingLoopAsync(session, pingStop.Token);
        try
        {
            while (session.Socket.State == WebSocketState.Open)
            {
                var (status, text) = await WebSocketText.ReceiveAsync(session.Socket, MaxFrameBytes, CancellationToken.None);
                if (status == WebSocketText.Status.Closed) break;
                if (status != WebSocketText.Status.Ok)
                {
                    await session.CloseAsync(Protocol.Close.BadFrame, "Bad frame");
                    break;
                }
                if (Parse(text!) is { } frame) HandleFrame(session, frame);
            }
        }
        finally
        {
            runtime.Hub.Unsubscribe(session);
            pingStop.Cancel();
            await pingLoop;
            sessions.Unregister(session);
            await session.CloseAsync((int)WebSocketCloseStatus.NormalClosure, "Bye");
            logger.LogInformation("Device session ended ({Device})", device.Name);
        }
    }

    private void HandleFrame(DeviceSession session, ClientFrame frame)
    {
        switch (frame.Type)
        {
            case "action":
                if (string.IsNullOrEmpty(frame.ActionId) || frame.ActionId.Length > 64 || string.IsNullOrEmpty(frame.Id)) return;
                runtime.Dispatcher.Dispatch(session.DeviceId,
                    new ActionRequest(frame.ActionId, frame.Id, frame.T, frame.ConfirmNonce, frame.Args), session.Send);
                return;
            case "resync":
                runtime.Hub.Resync(session);
                return;
            case "query":
                session.Send(runtime.Dispatcher.QueryResults(session.DeviceId, frame.ActionIds ?? [], runtime.BootId));
                return;
        }
    }

    private async Task PingLoopAsync(DeviceSession session, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(options.PingInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
                session.Send(new { type = "ping", tHost = runtime.Time.GetUtcNow().ToUnixTimeMilliseconds() });
        }
        catch (OperationCanceledException) { }
    }

    private static ClientFrame? Parse(string text)
    {
        try { return JsonSerializer.Deserialize<ClientFrame>(text, Protocol.Json); }
        catch (JsonException) { return null; }
    }

    private static async Task CloseAsync(WebSocket ws, int code, string reason)
    {
        try
        {
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await ws.CloseOutputAsync((WebSocketCloseStatus)code, reason, timeout.Token);
            }
        }
        catch (WebSocketException) { }
        catch (OperationCanceledException) { ws.Abort(); }
    }
}
