using Windows.Win32;
using Windows.Win32.System.Performance;
using Windows.Win32.System.SystemInformation;

namespace DeckHost.Core.Platform;

public sealed record SystemSample(double CpuPercent, double RamPercent, double RamUsedGb, double RamTotalGb,
    double DiskActivePercent, double NetDownBytesPerSec, double NetUpBytesPerSec);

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

        return new SystemSample(
            CpuPercent: Math.Round(Math.Clamp(Value(_cpu), 0, 100), 1),
            RamPercent: mem.dwMemoryLoad,
            RamUsedGb: Math.Round(used, 1),
            RamTotalGb: Math.Round(total, 1),
            DiskActivePercent: Math.Round(Math.Clamp(100 - Value(_diskIdle), 0, 100), 1),
            NetDownBytesPerSec: Math.Round(Sum(_netDown)),
            NetUpBytesPerSec: Math.Round(Sum(_netUp)));
    }

    private PDH_HCOUNTER Add(string path)
    {
        PDH_HCOUNTER counter;
        fixed (char* p = path)
            Check(PInvoke.PdhAddEnglishCounter(_query, p, 0, &counter), "PdhAddEnglishCounter " + path);
        return counter;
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
