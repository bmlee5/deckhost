using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace DeckHost.Core.Adb;

public sealed class AdbException(string message) : Exception(message);

/// <summary>
/// Minimal ADB host (smart-socket) protocol client: requests are a 4-hex-digit length + payload;
/// replies are OKAY, or FAIL + 4-hex length + message. No shell: services are ever used.
/// </summary>
internal sealed class AdbConnection : IAsyncDisposable
{
    private readonly TcpClient _client;
    private readonly NetworkStream _stream;

    private AdbConnection(TcpClient client)
    {
        _client = client;
        _stream = client.GetStream();
    }

    public static async Task<AdbConnection> OpenAsync(IPEndPoint endpoint, CancellationToken ct)
    {
        var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            await client.ConnectAsync(endpoint, timeout.Token);
            return new AdbConnection(client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public async Task SendAsync(string request, CancellationToken ct)
    {
        var payload = Encoding.UTF8.GetBytes(request);
        var header = Encoding.ASCII.GetBytes(payload.Length.ToString("X4", CultureInfo.InvariantCulture));
        await _stream.WriteAsync(header, ct);
        await _stream.WriteAsync(payload, ct);
    }

    /// <summary>Send a request and require a single OKAY.</summary>
    public async Task RequestAsync(string request, CancellationToken ct)
    {
        await SendAsync(request, ct);
        var status = await ReadExactAsync(4, ct) ?? throw new AdbException("ADB closed the connection");
        if (status == "OKAY") return;
        if (status == "FAIL") throw new AdbException(await ReadLengthPrefixedAsync(ct) ?? "FAIL");
        throw new AdbException($"Unexpected ADB reply '{status}'");
    }

    /// <summary>
    /// Read a device-service reply tolerantly: any number of OKAYs, then optionally one length-prefixed
    /// payload, until EOF. Throws on FAIL. Returns the payload (or "" if none).
    /// </summary>
    public async Task<string> ReadServiceReplyAsync(CancellationToken ct)
    {
        var sawOkay = false;
        while (true)
        {
            var chunk = await ReadExactAsync(4, ct);
            if (chunk is null)
            {
                if (!sawOkay) throw new AdbException("ADB closed the connection");
                return "";
            }
            if (chunk == "OKAY") { sawOkay = true; continue; }
            if (chunk == "FAIL") throw new AdbException(await ReadLengthPrefixedAsync(ct) ?? "FAIL");
            if (int.TryParse(chunk, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var len))
                return len == 0 ? "" : await ReadExactAsync(len, ct) ?? "";
            throw new AdbException($"Unexpected ADB reply '{chunk}'");
        }
    }

    public async Task<string?> ReadLengthPrefixedAsync(CancellationToken ct)
    {
        var header = await ReadExactAsync(4, ct);
        if (header is null) return null;
        if (!int.TryParse(header, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var len))
            throw new AdbException("Malformed ADB length header");
        return len == 0 ? "" : await ReadExactAsync(len, ct);
    }

    private async Task<string?> ReadExactAsync(int count, CancellationToken ct)
    {
        var buffer = new byte[count];
        var read = 0;
        while (read < count)
        {
            var n = await _stream.ReadAsync(buffer.AsMemory(read), ct);
            if (n == 0) return read == 0 ? null : throw new AdbException("ADB connection closed mid-message");
            read += n;
        }
        return Encoding.UTF8.GetString(buffer);
    }

    public async ValueTask DisposeAsync()
    {
        await _stream.DisposeAsync();
        _client.Dispose();
    }
}
