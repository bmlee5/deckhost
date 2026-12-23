using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DeckHost.Core.Adb;

public enum AdbStatus
{
    Starting,
    AdbNotFound,
    ServerUnavailable,
    NoDevice,
    MultipleDevices,
    Unauthorized,
    DeviceOffline,
    ReverseFailed,
    Connected,
}

public sealed record AdbState(AdbStatus Status, string? Serial = null, string? Detail = null)
{
    public string Describe() => Status switch
    {
        AdbStatus.Starting => "ADB: starting",
        AdbStatus.AdbNotFound => "ADB not found",
        AdbStatus.ServerUnavailable => "ADB server unavailable",
        AdbStatus.NoDevice => "No tablet connected",
        AdbStatus.MultipleDevices => "Several devices - pick one in Settings",
        AdbStatus.Unauthorized => "Unauthorized device - accept the prompt on the tablet",
        AdbStatus.DeviceOffline => "Tablet offline",
        AdbStatus.ReverseFailed => "adb reverse failed",
        AdbStatus.Connected => $"Tablet connected ({Serial})",
        _ => Status.ToString(),
    };
}

public sealed record AdbDevice(string Serial, string State);

public sealed class AdbTrackerOptions
{
    public IPEndPoint Endpoint { get; init; } = new(IPAddress.Loopback, 5037);
    /// <summary>adb.exe used only for 'start-server'; null = never start a server.</summary>
    public string? AdbPath { get; init; }
    public int DevicePort { get; init; } = 8787;
    public int HostPort { get; init; } = 8787;
    public TimeSpan VerifyInterval { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan StartServerCooldown { get; init; } = TimeSpan.FromSeconds(60);
    public Func<string?> PinnedSerial { get; init; } = () => null;
    public ILogger Logger { get; init; } = NullLogger.Instance;
}

/// <summary>
/// Keeps `adb reverse tcp:8787 tcp:8787` alive (SPEC §1): a persistent host:track-devices socket,
/// re-applies the reverse mapping on attach, on resume, and when a periodic list-forward check misses it.
/// </summary>
public sealed class AdbTracker : IAsyncDisposable
{
    private readonly AdbTrackerOptions _o;
    private readonly CancellationTokenSource _cts = new();
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private volatile IReadOnlyList<AdbDevice> _devices = [];
    private volatile bool _trackerUp;
    private AdbState _state = new(AdbStatus.Starting);
    private volatile string? _reversedSerial;
    private volatile bool _forceReapply;
    private DateTime _lastStartServer = DateTime.MinValue;
    private Task? _trackLoop, _maintainLoop;

    public AdbTracker(AdbTrackerOptions options) => _o = options;

    public AdbState State => Volatile.Read(ref _state);
    public IReadOnlyList<AdbDevice> Devices => _devices;
    public event Action<AdbState>? StateChanged;

    public void Start()
    {
        _trackLoop = Task.Run(() => TrackLoopAsync(_cts.Token));
        _maintainLoop = Task.Run(() => MaintainLoopAsync(_cts.Token));
    }

    /// <summary>Call on WM_POWERBROADCAST resume: the mapping is usually lost across sleep.</summary>
    public void RequestReapply()
    {
        _forceReapply = true;
        _wake.Writer.TryWrite(true);
    }

    public static string? LocateAdb(string? overridePath)
    {
        if (!string.IsNullOrWhiteSpace(overridePath)) return File.Exists(overridePath) ? overridePath : null;
        // The saved user/machine PATH too: a tool installed after this process (or its parent shell) started,
        // such as winget's platform-tools, is only visible there.
        var path = string.Join(Path.PathSeparator,
            Environment.GetEnvironmentVariable("PATH"),
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User),
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine));
        foreach (var dir in path.Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            try
            {
                var candidate = Path.Combine(dir.Trim(), "adb.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException) { }
        }
        var sdk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Android", "Sdk", "platform-tools", "adb.exe");
        if (File.Exists(sdk)) return sdk;
        var winget = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WinGet", "Links", "adb.exe");
        return File.Exists(winget) ? winget : null;
    }

    private async Task TrackLoopAsync(CancellationToken ct)
    {
        var backoff = _o.InitialBackoff;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var conn = await AdbConnection.OpenAsync(_o.Endpoint, ct);
                await conn.RequestAsync("host:track-devices", ct);
                _trackerUp = true;
                backoff = _o.InitialBackoff;
                _o.Logger.LogInformation("ADB track-devices connected");
                while (!ct.IsCancellationRequested)
                {
                    var payload = await conn.ReadLengthPrefixedAsync(ct);
                    if (payload is null) break; // server went away
                    _devices = ParseDevices(payload);
                    _wake.Writer.TryWrite(true);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is SocketException or IOException or AdbException or OperationCanceledException)
            {
                _o.Logger.LogDebug("ADB tracker connection failed: {Message}", ex.Message);
            }

            _trackerUp = false;
            _devices = [];
            _reversedSerial = null;
            SetState(new AdbState(_o.AdbPath is null ? AdbStatus.AdbNotFound : AdbStatus.ServerUnavailable));
            TryStartServer();

            try { await Task.Delay(Jitter(backoff), ct); }
            catch (OperationCanceledException) { return; }
            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, _o.MaxBackoff.Ticks));
        }
    }

    private async Task MaintainLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_o.VerifyInterval);
        var tick = timer.WaitForNextTickAsync(ct).AsTask();
        while (!ct.IsCancellationRequested)
        {
            var wake = _wake.Reader.WaitToReadAsync(ct).AsTask();
            var fired = await Task.WhenAny(tick, wake);
            if (ct.IsCancellationRequested) return;
            var verify = fired == tick;
            if (verify) tick = timer.WaitForNextTickAsync(ct).AsTask();
            while (_wake.Reader.TryRead(out _)) { }

            try { await EvaluateAsync(verify, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is SocketException or IOException or AdbException or OperationCanceledException)
            {
                _o.Logger.LogWarning("ADB reverse maintenance failed: {Message}", ex.Message);
                _reversedSerial = null;
                if (_trackerUp) SetState(new AdbState(AdbStatus.ReverseFailed, Detail: ex.Message));
            }
        }
    }

    private async Task EvaluateAsync(bool verify, CancellationToken ct)
    {
        if (!_trackerUp) return;
        var devices = _devices;
        if (devices.Count == 0)
        {
            _reversedSerial = null;
            SetState(new AdbState(AdbStatus.NoDevice));
            return;
        }

        var pinned = _o.PinnedSerial();
        AdbDevice? target = pinned is not null
            ? devices.FirstOrDefault(d => d.Serial == pinned)
            : devices.Count == 1 ? devices[0] : null;
        if (target is null)
        {
            _reversedSerial = null;
            SetState(pinned is null ? new AdbState(AdbStatus.MultipleDevices) : new AdbState(AdbStatus.NoDevice, pinned));
            return;
        }

        switch (target.State)
        {
            case "unauthorized":
                _reversedSerial = null;
                SetState(new AdbState(AdbStatus.Unauthorized, target.Serial));
                return;
            case not "device":
                _reversedSerial = null;
                SetState(new AdbState(AdbStatus.DeviceOffline, target.Serial, target.State));
                return;
        }

        var force = _forceReapply;
        _forceReapply = false;
        var needApply = force || _reversedSerial != target.Serial;
        if (!needApply && verify) needApply = !await HasReverseAsync(target.Serial, ct);
        if (needApply)
        {
            await ApplyReverseAsync(target.Serial, ct);
            _reversedSerial = target.Serial;
            _o.Logger.LogInformation("adb reverse tcp:{Device} -> tcp:{Host} applied", _o.DevicePort, _o.HostPort);
        }
        SetState(new AdbState(AdbStatus.Connected, target.Serial));
    }

    private async Task<bool> HasReverseAsync(string serial, CancellationToken ct)
    {
        await using var conn = await AdbConnection.OpenAsync(_o.Endpoint, ct);
        await conn.RequestAsync($"host:transport:{serial}", ct);
        await conn.SendAsync("reverse:list-forward", ct);
        var list = await conn.ReadServiceReplyAsync(ct);
        var expected = $"tcp:{_o.DevicePort} tcp:{_o.HostPort}";
        return list.Split('\n').Any(line => line.Trim().EndsWith(expected, StringComparison.Ordinal));
    }

    private async Task ApplyReverseAsync(string serial, CancellationToken ct)
    {
        await using var conn = await AdbConnection.OpenAsync(_o.Endpoint, ct);
        await conn.RequestAsync($"host:transport:{serial}", ct);
        await conn.SendAsync($"reverse:forward:tcp:{_o.DevicePort};tcp:{_o.HostPort}", ct);
        await conn.ReadServiceReplyAsync(ct);
    }

    private void TryStartServer()
    {
        var adb = _o.AdbPath;
        if (adb is null || !File.Exists(adb)) return;
        if (DateTime.UtcNow - _lastStartServer < _o.StartServerCooldown) return;
        _lastStartServer = DateTime.UtcNow;
        try
        {
            var psi = new ProcessStartInfo(adb) { UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add("start-server");
            using var p = Process.Start(psi);
            p?.WaitForExit(10_000);
            _o.Logger.LogInformation("Ran adb start-server");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _o.Logger.LogWarning("adb start-server failed: {Message}", ex.Message);
        }
    }

    internal static IReadOnlyList<AdbDevice> ParseDevices(string payload) =>
        payload.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split('\t'))
            .Where(parts => parts.Length >= 2)
            .Select(parts => new AdbDevice(parts[0], parts[1]))
            .ToArray();

    private void SetState(AdbState next)
    {
        var prev = Interlocked.Exchange(ref _state, next);
        if (prev != next) StateChanged?.Invoke(next);
    }

    private static TimeSpan Jitter(TimeSpan t) => t * (0.8 + Random.Shared.NextDouble() * 0.4);

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try
        {
            if (_trackLoop is not null) await _trackLoop;
            if (_maintainLoop is not null) await _maintainLoop;
        }
        catch (OperationCanceledException) { }
        _cts.Dispose();
    }
}
