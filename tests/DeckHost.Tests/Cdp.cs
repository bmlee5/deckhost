using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace DeckHost.Tests;

/// <summary>
/// Minimal Chrome DevTools Protocol driver for end-to-end tests of the tablet page: a real headless Chrome
/// against a real DeckServer (real CSP, real service worker). Returns null when Chrome isn't installed.
/// </summary>
public sealed class Cdp : IAsyncDisposable
{
    private readonly Process _chrome;
    private readonly string _profile;
    private readonly ClientWebSocket _ws;
    private int _id;

    private Cdp(Process chrome, string profile, ClientWebSocket ws)
    {
        _chrome = chrome;
        _profile = profile;
        _ws = ws;
    }

    public static string? FindChrome() => new[]
    {
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Google\Chrome\Application\chrome.exe"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Google\Chrome\Application\chrome.exe"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Google\Chrome\Application\chrome.exe"),
    }.FirstOrDefault(File.Exists);

    public static async Task<Cdp?> LaunchAsync(string url)
    {
        var exe = FindChrome();
        if (exe is null) return null;
        var profile = TempDir.Create();
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in new[]
                 {
                     "--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
                     "--disable-extensions", "--remote-debugging-port=0", $"--user-data-dir={profile}",
                     "--window-size=960,600", url,
                 })
            psi.ArgumentList.Add(a);
        var chrome = Process.Start(psi)!;
        chrome.OutputDataReceived += (_, _) => { };
        chrome.ErrorDataReceived += (_, _) => { };
        chrome.BeginOutputReadLine();
        chrome.BeginErrorReadLine();

        var portFile = Path.Combine(profile, "DevToolsActivePort");
        var deadline = DateTime.UtcNow.AddSeconds(20);
        string? port = null;
        while (DateTime.UtcNow < deadline && port is null)
        {
            try { port = File.ReadLines(portFile).FirstOrDefault(); } catch (IOException) { }
            if (port is null) await Task.Delay(100);
        }
        if (port is null) throw new TimeoutException("Chrome did not open a DevTools port");

        using var http = new HttpClient();
        string? wsUrl = null;
        while (DateTime.UtcNow < deadline && wsUrl is null)
        {
            var list = JsonDocument.Parse(await http.GetStringAsync($"http://127.0.0.1:{port}/json/list")).RootElement;
            wsUrl = list.EnumerateArray().Where(t => t.GetProperty("type").GetString() == "page")
                .Select(t => t.GetProperty("webSocketDebuggerUrl").GetString()).FirstOrDefault();
            if (wsUrl is null) await Task.Delay(100);
        }
        var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(wsUrl!), CancellationToken.None);
        return new Cdp(chrome, profile, ws);
    }

    public async Task<JsonElement> CallAsync(string method, object? parameters = null)
    {
        var id = ++_id;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { id, method, @params = parameters ?? new { } });
        await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var buffer = new byte[64 * 1024];
        while (true)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult r;
            do
            {
                r = await _ws.ReceiveAsync(buffer, cts.Token);
                ms.Write(buffer, 0, r.Count);
            } while (!r.EndOfMessage);
            var msg = JsonDocument.Parse(Encoding.UTF8.GetString(ms.ToArray())).RootElement.Clone();
            if (msg.TryGetProperty("id", out var got) && got.GetInt32() == id) return msg;
        }
    }

    /// <summary>Evaluates in the page; null when the page is mid-navigation or the expression threw.</summary>
    public async Task<JsonElement?> EvalAsync(string expression)
    {
        var msg = await CallAsync("Runtime.evaluate", new { expression, returnByValue = true, awaitPromise = true });
        if (!msg.TryGetProperty("result", out var result) || result.TryGetProperty("exceptionDetails", out _)) return null;
        return result.GetProperty("result").TryGetProperty("value", out var v) ? v : null;
    }

    public async Task<string?> TextAsync(string expression) =>
        await EvalAsync(expression) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

    public async Task WaitAsync(string condition, int timeoutMs = 10000, string? because = null)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (await EvalAsync($"!!({condition})") is { ValueKind: JsonValueKind.True }) return;
            await Task.Delay(50);
        }
        Assert.Fail($"Timed out waiting for: {because ?? condition}");
    }

    public async ValueTask DisposeAsync()
    {
        try { await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None); } catch (Exception) { }
        _ws.Dispose();
        try { _chrome.Kill(entireProcessTree: true); await _chrome.WaitForExitAsync(); } catch (Exception) { }
        _chrome.Dispose();
        for (var i = 0; i < 10; i++)
        {
            try { Directory.Delete(_profile, recursive: true); break; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { await Task.Delay(200); }
        }
    }
}
