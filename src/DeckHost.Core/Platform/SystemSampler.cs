using Microsoft.Win32;
using Windows.Win32;
using Windows.Win32.System.Performance;
using Windows.Win32.System.SystemInformation;

namespace DeckHost.Core.Platform;

public sealed record SystemSample(double CpuPercent, double RamPercent, double RamUsedGb, double RamTotalGb,
    double DiskActivePercent, double NetDownBytesPerSec, double NetUpBytesPerSec,
    double? GpuPercent = null, double? VramUsedGb = null,
    double? CpuGhz = null, double? SwapUsedGb = null, double? SwapTotalGb = null);

public interface ISystemSampler : IDisposable
{
    /// <summary>Returns null on the first call (rate counters need two samples).</summary>
    SystemSample? Sample();
}

/// <summary>
/// CPU / disk / network via PDH with English counter names (works on non-English Windows), RAM via
/// GlobalMemoryStatusEx (SPEC §3.1). No kernel drivers, no WMI.
/// </summary>
public sealed unsafe class PdhSystemSampler : ISystemSampler
{
    private const uint PdhMoreData = 0x800007D2;
    private static readonly PDH_FMT Double = (PDH_FMT)0x00000200;          // PDH_FMT_DOUBLE
    private static readonly PDH_FMT DoubleNoCap = (PDH_FMT)0x00008200;     // | PDH_FMT_NOCAP100

    private readonly PDH_HQUERY _query;
    private readonly PDH_HCOUNTER _cpu, _diskIdle, _netDown, _netUp;
    private readonly PDH_HCOUNTER? _gpu, _vram, _cpuPerf, _pagefilePct;
    private readonly int _cpuBaseMhz;
    private bool _primed;

    public PdhSystemSampler()
    {
        PDH_HQUERY q;
        Check(PInvoke.PdhOpenQuery(default, 0, &q), "PdhOpenQuery");
        _query = q;
        _cpu = Add(@"\Processor Information(_Total)\% Processor Utility");
        _diskIdle = Add(@"\PhysicalDisk(_Total)\% Idle Time");
        _netDown = Add(@"\Network Interface(*)\Bytes Received/sec");
        _netUp = Add(@"\Network Interface(*)\Bytes Sent/sec");
        _gpu = TryAdd(@"\GPU Engine(*)\Utilization Percentage");
        _vram = TryAdd(@"\GPU Adapter Memory(*)\Dedicated Usage");
        _cpuPerf = TryAdd(@"\Processor Information(_Total)\% Processor Performance");
        _pagefilePct = TryAdd(@"\Paging File(_Total)\% Usage");
        _cpuBaseMhz = ReadBaseMhz();
    }

    private static int ReadBaseMhz()
    {
        try
        {
            var raw = Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "~MHz", null);
            return raw is int m && m > 0 ? m : 0;
        }
        catch (Exception) { return 0; }
    }

    public SystemSample? Sample()
    {
        if (PInvoke.PdhCollectQueryData(_query) != 0) return null;
        if (!_primed)
        {
            _primed = true;
            return null;
        }

        var mem = new MEMORYSTATUSEX { dwLength = (uint)sizeof(MEMORYSTATUSEX) };
        PInvoke.GlobalMemoryStatusEx(&mem);
        var total = mem.ullTotalPhys / 1073741824.0;
        var used = (mem.ullTotalPhys - mem.ullAvailPhys) / 1073741824.0;
        var swapTotal = Math.Max(0, (mem.ullTotalPageFile - mem.ullTotalPhys) / 1073741824.0);
        double? swapUsed = _pagefilePct is { } pf ? Math.Round(swapTotal * Math.Clamp(Value(pf), 0, 100) / 100.0, 1) : null;
        double? cpuGhz = _cpuBaseMhz > 0 && _cpuPerf is { } perf
            ? Math.Round((_cpuBaseMhz / 1000.0) * (Math.Clamp(Value(perf), 0, 300) / 100.0), 2)
            : null;

        return new SystemSample(
            CpuPercent: Math.Round(Math.Clamp(Value(_cpu), 0, 100), 1),
            RamPercent: mem.dwMemoryLoad,
            RamUsedGb: Math.Round(used, 1),
            RamTotalGb: Math.Round(total, 1),
            DiskActivePercent: Math.Round(Math.Clamp(100 - Value(_diskIdle), 0, 100), 1),
            NetDownBytesPerSec: Math.Round(Sum(_netDown)),
            NetUpBytesPerSec: Math.Round(Sum(_netUp)),
            GpuPercent: _gpu is { } gpu ? GpuUtilization(gpu) : null,
            VramUsedGb: _vram is { } vram ? Math.Round(Sum(vram) / 1073741824.0, 1) : null,
            CpuGhz: cpuGhz,
            SwapUsedGb: swapUsed,
            SwapTotalGb: Math.Round(swapTotal, 1));
    }

    private PDH_HCOUNTER Add(string path)
    {
        PDH_HCOUNTER counter;
        fixed (char* p = path)
            Check(PInvoke.PdhAddEnglishCounter(_query, p, 0, &counter), "PdhAddEnglishCounter " + path);
        return counter;
    }

    private PDH_HCOUNTER? TryAdd(string path)
    {
        PDH_HCOUNTER counter;
        fixed (char* p = path)
            return PInvoke.PdhAddEnglishCounter(_query, p, 0, &counter) == 0 ? counter : null;
    }

    /// <summary>Matches Task Manager: sum utilization per GPU engine type, then report the busiest engine.</summary>
    private static double? GpuUtilization(PDH_HCOUNTER counter)
    {
        uint size = 0, count = 0;
        if (PInvoke.PdhGetFormattedCounterArray(counter, Double, &size, &count, null) != PdhMoreData || size == 0) return null;
        var buffer = new byte[size];
        var byEngine = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        fixed (byte* b = buffer)
        {
            var items = (PDH_FMT_COUNTERVALUE_ITEM_W*)b;
            if (PInvoke.PdhGetFormattedCounterArray(counter, Double, &size, &count, items) != 0) return null;
            for (var i = 0; i < count; i++)
            {
                var name = items[i].szName.ToString();
                var idx = name.IndexOf("engtype_", StringComparison.OrdinalIgnoreCase);
                var engine = idx >= 0 ? name[(idx + 8)..] : name;
                var v = items[i].FmtValue.Anonymous.doubleValue;
                if (double.IsFinite(v) && v > 0)
                    byEngine[engine] = byEngine.GetValueOrDefault(engine) + v;
            }
        }
        return byEngine.Count == 0 ? 0 : Math.Round(Math.Clamp(byEngine.Values.Max(), 0, 100), 1);
    }

    private static double Value(PDH_HCOUNTER counter)
    {
        PDH_FMT_COUNTERVALUE value;
        return PInvoke.PdhGetFormattedCounterValue(counter, DoubleNoCap, null, &value) == 0
            ? value.Anonymous.doubleValue : 0;
    }

    private static double Sum(PDH_HCOUNTER counter)
    {
        uint size = 0, count = 0;
        if (PInvoke.PdhGetFormattedCounterArray(counter, Double, &size, &count, null) != PdhMoreData || size == 0) return 0;
        var buffer = new byte[size];
        fixed (byte* b = buffer)
        {
            var items = (PDH_FMT_COUNTERVALUE_ITEM_W*)b;
            if (PInvoke.PdhGetFormattedCounterArray(counter, Double, &size, &count, items) != 0) return 0;
            double sum = 0;
            for (var i = 0; i < count; i++) sum += items[i].FmtValue.Anonymous.doubleValue;
            return sum;
        }
    }

    private static void Check(uint status, string what)
    {
        if (status != 0) throw new InvalidOperationException($"{what} failed (0x{status:X8})");
    }

    public void Dispose() => PInvoke.PdhCloseQuery(_query);
}
