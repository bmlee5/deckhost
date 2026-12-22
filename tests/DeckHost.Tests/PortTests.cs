using System.Net;
using System.Net.Sockets;
using DeckHost.Core.Plugins;
using DeckHost.Core.Security;
using DeckHost.Core.Server;

namespace DeckHost.Tests;

/// <summary>M1: a port squatter fails loud (no port switching); our bind is exclusive.</summary>
public sealed class PortTests
{
    [Fact]
    public async Task Squatter_on_the_port_fails_loud()
    {
        using var squatter = new TcpListener(IPAddress.Loopback, 0);
        squatter.Start();
        var port = ((IPEndPoint)squatter.LocalEndpoint).Port;

        var dir = TempDir.Create();
        try
        {
            var devices = new DeviceStore(Path.Combine(dir, "d.json"));
            var ex = await Assert.ThrowsAsync<PortInUseException>(() => DeckServer.StartAsync(
                new DeckServerOptions { Port = port, WebRoot = Path.Combine(dir, "www") },
                devices, new PairingService(devices), new DeckRuntime()));
            Assert.Equal(port, ex.Port);
            Assert.Contains("NOT SAFE", ex.Message);
        }
        finally { TempDir.Delete(dir); }
    }

    [Fact]
    public async Task Bound_port_cannot_be_shared_even_with_reuseaddr()
    {
        await using var host = await TestHost.StartAsync();
        using var intruder = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        intruder.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        Assert.Throws<SocketException>(() => intruder.Bind(new IPEndPoint(IPAddress.Loopback, host.Port)));
    }
}
