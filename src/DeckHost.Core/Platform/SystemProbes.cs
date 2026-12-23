using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using Microsoft.Win32;

namespace DeckHost.Core.Platform;

public sealed record HardwareInfo(string? CpuName, int CpuThreads)
{
    public static HardwareInfo Read()
    {
        string? name = null;
        try
        {
            var raw = Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null) as string;
            name = string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
        }
        catch (Exception) { }
        return new HardwareInfo(name, Environment.ProcessorCount);
    }
}

public sealed record GpuExtraSample(string Name, double? TempC, double? PowerW, double? VramUsedGb, double? VramTotalGb, double? UtilPct);

public interface INvidiaSmiProbe
{
    bool IsAvailable { get; }
    Task<GpuExtraSample?> SampleAsync(CancellationToken ct);
}

/// <summary>Zero-admin, zero-driver GPU telemetry via the official NVIDIA `nvidia-smi` CLI.</summary>
public sealed class NvidiaSmiProbe : INvidiaSmiProbe
{
    private readonly string? _exe = Locate();

    public bool IsAvailable => _exe is not null;

    public static string? Locate()
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            try
            {
                var c = Path.Combine(dir.Trim(), "nvidia-smi.exe");
                if (File.Exists(c)) return c;
            }
            catch (ArgumentException) { }
        }
        string[] fallbacks =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "nvidia-smi.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", "nvidia-smi.exe"),
        ];
        return fallbacks.FirstOrDefault(File.Exists);
    }

    public async Task<GpuExtraSample?> SampleAsync(CancellationToken ct)
    {
        if (_exe is null) return null;
        try
        {
            var psi = new ProcessStartInfo(_exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("--query-gpu=name,temperature.gpu,power.draw,memory.used,memory.total,utilization.gpu");
            psi.ArgumentList.Add("--format=csv,noheader,nounits");
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            var stdout = await proc.StandardOutput.ReadToEndAsync(timeout.Token);
            await proc.WaitForExitAsync(timeout.Token);
            return proc.ExitCode == 0 ? ParseCsv(stdout) : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or OperationCanceledException or IOException)
        {
            return null;
        }
    }

    internal static GpuExtraSample? ParseCsv(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        var line = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        if (line is null) return null;
        var parts = line.Split(',').Select(p => p.Trim()).ToArray();
        if (parts.Length < 6) return null;

        var usedMb = ParseNum(parts[3]);
        var totalMb = ParseNum(parts[4]);
        return new GpuExtraSample(
            Name: parts[0],
            TempC: ParseNum(parts[1]),
            PowerW: ParseNum(parts[2]),
            VramUsedGb: usedMb is { } u ? Math.Round(u / 1024.0, 1) : null,
            VramTotalGb: totalMb is { } t ? Math.Round(t / 1024.0, 1) : null,
            UtilPct: ParseNum(parts[5]));
    }

    private static double? ParseNum(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : null;
}

public sealed record PingSample(int? RttMs, int LossPct);

/// <summary>Rolling window of recent ICMP probe outcomes to compute packet loss %.</summary>
internal sealed class PingRing(int capacity = 20)
{
    private readonly Queue<bool> _outcomes = new(capacity);
    private int? _lastRtt;

    public PingSample Record(bool ok, int rttMs)
    {
        if (_outcomes.Count >= capacity) _outcomes.Dequeue();
        _outcomes.Enqueue(ok);
        if (ok) _lastRtt = rttMs;
        var lost = _outcomes.Count(x => !x);
        var lossPct = _outcomes.Count == 0 ? 0 : (int)Math.Round(lost * 100.0 / _outcomes.Count);
        return new PingSample(ok ? rttMs : null, lossPct);
    }

    public int? LastGoodRtt => _lastRtt;
}

public interface INetworkPingProbe
{
    Task<PingSample> ProbeAsync(CancellationToken ct);
}

public sealed class SystemNetPingProbe(string host = "1.1.1.1") : INetworkPingProbe
{
    private readonly PingRing _ring = new(20);
    private readonly object _gate = new();

    public async Task<PingSample> ProbeAsync(CancellationToken ct)
    {
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(host, 1500);
            var ok = reply.Status == IPStatus.Success;
            lock (_gate) return _ring.Record(ok, ok ? (int)reply.RoundtripTime : 0);
        }
        catch (Exception ex) when (ex is PingException or InvalidOperationException or NotSupportedException)
        {
            lock (_gate) return _ring.Record(false, 0);
        }
    }
}

public sealed record DriveSample(string Name, int UsedPct, double UsedGb, double TotalGb);

public static class DriveInfoProbe
{
    public static IReadOnlyList<DriveSample> Read()
    {
        var list = new List<DriveSample>(6);
        try
        {
            foreach (var d in DriveInfo.GetDrives().OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (d.DriveType != DriveType.Fixed || !d.IsReady || d.TotalSize <= 0) continue;
                var totalGb = d.TotalSize / 1073741824.0;
                var usedGb = (d.TotalSize - d.AvailableFreeSpace) / 1073741824.0;
                var pct = (int)Math.Clamp(Math.Round(usedGb * 100.0 / totalGb), 0, 100);
                var label = d.Name.TrimEnd('\\');
                list.Add(new DriveSample(label, pct, Math.Round(usedGb, 0), Math.Round(totalGb, 0)));
                if (list.Count >= 6) break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return list;
    }
}
