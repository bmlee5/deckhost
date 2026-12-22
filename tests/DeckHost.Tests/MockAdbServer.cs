using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace DeckHost.Tests;

/// <summary>
/// Speaks just enough of the ADB host protocol for AdbTracker: host:track-devices,
/// host:transport:&lt;serial&gt;, reverse:forward and reverse:list-forward.
/// </summary>
public sealed class MockAdbServer : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, string> _devices = new();
    private readonly ConcurrentDictionary<string, byte> _reverses = new();
    private readonly ConcurrentBag<NetworkStream> _trackers = [];
    private TcpListener _listener;
    private CancellationTokenSource _cts = new();
    private int _forwardCalls;

    public MockAdbServer(int port = 0)
    {
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptLoopAsync(_listener, _cts.Token);
    }

    public int Port { get; }
    public IPEndPoint Endpoint => new(IPAddress.Loopback, Port);
    public int ForwardCalls => Volatile.Read(ref _forwardCalls);
    public bool HasReverse(string serial) => _reverses.ContainsKey($"{serial} tcp:8787 tcp:8787");

    public void SetDevice(string serial, string state)
    {
        _devices[serial] = state;
        PushDeviceList();
    }

    public void RemoveDevice(string serial)
    {
        _devices.TryRemove(serial, out _);
        _reverses.Clear();
        PushDeviceList();
    }

    /// <summary>Simulates `adb reverse --remove-all` run by someone else.</summary>
    public void ClearReverses() => _reverses.Clear();

    /// <summary>Simulates `adb kill-server` + a fresh server on the same port (reverse state is lost).</summary>
    public async Task RestartAsync(TimeSpan downtime)
    {
        _cts.Cancel();
        _listener.Stop();
        foreach (var t in _trackers) t.Dispose();
        _trackers.Clear();
        _reverses.Clear();
        await Task.Delay(downtime);
        _cts = new CancellationTokenSource();
        _listener = new TcpListener(IPAddress.Loopback, Port);
        _listener.Start();
        _ = AcceptLoopAsync(_listener, _cts.Token);
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(ct); }
            catch (Exception) { return; }
            _ = HandleAsync(client, ct);
        }
    }

    private async Task HandleAsync(TcpClient client, CancellationToken ct)
    {
        var stream = client.GetStream();
        var keepOpen = false;
        try
        {
            var request = await ReadRequestAsync(stream, ct);
            if (request == "host:track-devices")
            {
                await WriteAsync(stream, "OKAY");
                await WriteAsync(stream, Framed(DeviceList()));
                _trackers.Add(stream);
                keepOpen = true;
                return;
            }
            if (request?.StartsWith("host:transport:", StringComparison.Ordinal) == true)
            {
                var serial = request["host:transport:".Length..];
                if (!_devices.TryGetValue(serial, out var state) || state != "device")
                {
                    await WriteAsync(stream, "FAIL" + Framed("device not found"));
                    return;
                }
                await WriteAsync(stream, "OKAY");
                var service = await ReadRequestAsync(stream, ct);
                if (service?.StartsWith("reverse:forward:", StringComparison.Ordinal) == true)
                {
                    var spec = service["reverse:forward:".Length..].Replace(';', ' ');
                    _reverses[$"{serial} {spec}"] = 0;
                    Interlocked.Increment(ref _forwardCalls);
                    await WriteAsync(stream, "OKAY" + "OKAY");
                }
                else if (service == "reverse:list-forward")
                {
                    var list = string.Concat(_reverses.Keys.Where(k => k.StartsWith(serial + " ", StringComparison.Ordinal)).Select(k => k + "\n"));
                    await WriteAsync(stream, "OKAY" + "OKAY" + Framed(list));
                }
                else
                {
                    await WriteAsync(stream, "FAIL" + Framed("unsupported"));
                }
            }
        }
        catch (Exception) { }
        finally
        {
            if (!keepOpen) client.Dispose();
        }
    }

    private void PushDeviceList()
    {
        var frame = Encoding.ASCII.GetBytes(Framed(DeviceList()));
        foreach (var t in _trackers)
        {
            try { t.Write(frame); } catch (Exception) { }
        }
    }

    private string DeviceList() => string.Concat(_devices.Select(kv => $"{kv.Key}\t{kv.Value}\n"));

    private static string Framed(string s) => Encoding.UTF8.GetByteCount(s).ToString("X4", CultureInfo.InvariantCulture) + s;

    private static async Task WriteAsync(NetworkStream s, string text) => await s.WriteAsync(Encoding.UTF8.GetBytes(text));

    private static async Task<string?> ReadRequestAsync(NetworkStream s, CancellationToken ct)
    {
        var header = await ReadExactAsync(s, 4, ct);
        if (header is null) return null;
        var len = int.Parse(header, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return await ReadExactAsync(s, len, ct);
    }

    private static async Task<string?> ReadExactAsync(NetworkStream s, int n, CancellationToken ct)
    {
        var buf = new byte[n];
        var read = 0;
        while (read < n)
        {
            var r = await s.ReadAsync(buf.AsMemory(read), ct);
            if (r == 0) return null;
            read += r;
        }
        return Encoding.UTF8.GetString(buf);
    }

    public ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        foreach (var t in _trackers) t.Dispose();
        return ValueTask.CompletedTask;
    }
}
