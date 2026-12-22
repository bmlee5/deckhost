using System.Net;
using System.Net.Sockets;
using DeckHost.Core.Plugins;
using DeckHost.Core.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DeckHost.Core.Server;

public sealed class DeckServerOptions
{
    public const int DefaultPort = 8787;

    /// <summary>8787 in production. Tests pass 0 (ephemeral); never switched at runtime (SPEC §1).</summary>
    public int Port { get; init; } = DefaultPort;
    public string WebRoot { get; init; } = Path.Combine(AppContext.BaseDirectory, "wwwroot");
    public TimeSpan AuthTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan PingInterval { get; init; } = TimeSpan.FromSeconds(1);
    public ILoggerFactory LoggerFactory { get; init; } = NullLoggerFactory.Instance;
}

public sealed class PortInUseException(int port, Exception inner)
    : Exception($"Port {port} in use - NOT SAFE", inner)
{
    public int Port { get; } = port;
}

/// <summary>
/// Embedded Kestrel bound to 127.0.0.1 only, with an exclusive socket so no other process
/// can share or hijack the port (SPEC §1). Failing to bind is fatal: we never pick another port.
/// </summary>
public sealed class DeckServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly SessionManager _sessions;
    private readonly PortHolder _port;
    private readonly DeviceStore _devices;

    private DeckServer(WebApplication app, SessionManager sessions, PortHolder port, DeviceStore devices, Guid bootId)
    {
        _app = app;
        _sessions = sessions;
        _port = port;
        _devices = devices;
        BootId = bootId;
        _devices.DeviceRevoked += OnDeviceRevoked;
    }

    public Guid BootId { get; }
    public int Port => _port.Port;
    public int SessionCount => _sessions.Count;

    public static async Task<DeckServer> StartAsync(
        DeckServerOptions options, DeviceStore devices, PairingService pairing, DeckRuntime runtime,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(options.WebRoot);
        var bootId = runtime.BootId;
        var port = new PortHolder { Port = options.Port };
        var sessions = new SessionManager();

        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            ApplicationName = "DeckHost",
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = options.WebRoot,
        });
        builder.Services.AddSingleton(options.LoggerFactory);
        builder.WebHost.UseKestrelCore();
        builder.WebHost.UseSockets(s => s.CreateBoundListenSocket = CreateExclusiveSocket);
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = 16 * 1024;
            k.Limits.MaxRequestHeadersTotalSize = 16 * 1024;
            k.Listen(IPAddress.Loopback, options.Port);
        });

        var app = builder.Build();
        var logger = options.LoggerFactory.CreateLogger("DeckHost.Server");
        var ws = new WsEndpoint(devices, pairing, sessions, runtime, options, logger);
        var files = new PhysicalFileProvider(options.WebRoot);

        // UseWebSockets only exposes the upgrade feature (it accepts nothing by itself); it must run
        // before HostGuard so the guard can see IsWebSocketRequest and enforce WS-specific rules.
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) });
        app.UseMiddleware<HostGuard>(port);
        app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Path == "/ws") await ws.HandleAsync(ctx);
            else await next(ctx);
        });
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
        app.UseStaticFiles(new StaticFileOptions { FileProvider = files });
        app.Run(ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        });

        try
        {
            await app.StartAsync(ct);
        }
        catch (Exception ex) when (IsAddressInUse(ex))
        {
            await app.DisposeAsync();
            throw new PortInUseException(options.Port, ex);
        }

        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        port.Port = new Uri(address).Port;
        logger.LogInformation("Listening on 127.0.0.1:{Port}", port.Port);
        return new DeckServer(app, sessions, port, devices, bootId);
    }

    public async ValueTask DisposeAsync()
    {
        _devices.DeviceRevoked -= OnDeviceRevoked;
        await _sessions.CloseAllAsync(Protocol.Close.ServerStopping, "Host stopping");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await _app.StopAsync(stop.Token);
        await _app.DisposeAsync();
    }

    private void OnDeviceRevoked(string deviceId) =>
        _ = _sessions.CloseDeviceAsync(deviceId, Protocol.Close.Revoked, "Device revoked");

    private static Socket CreateExclusiveSocket(EndPoint endpoint)
    {
        var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
        {
            ExclusiveAddressUse = true,
            NoDelay = true,
        };
        try
        {
            socket.Bind(endpoint);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static bool IsAddressInUse(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is AddressInUseException) return true;
            if (e is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse or SocketError.AccessDenied }) return true;
        }
        return false;
    }
}
