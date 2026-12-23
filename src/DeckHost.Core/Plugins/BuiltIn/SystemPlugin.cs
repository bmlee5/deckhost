using System.ComponentModel;
using System.Text.Json;
using DeckHost.Core.Platform;
using Microsoft.Extensions.Logging;

namespace DeckHost.Core.Plugins.BuiltIn;

/// <summary>
/// CPU / GPU / RAM / Swap / disk / network / drive / ping / uptime telemetry (SPEC §3.1).
/// Zero kernel drivers and zero admin rights. Also exposes system.taskManager.
/// </summary>
public sealed class SystemPlugin(
    Func<ISystemSampler> createSampler,
    TimeSpan? interval = null,
    Action? openTaskManager = null,
    INvidiaSmiProbe? gpuProbe = null,
    INetworkPingProbe? pingProbe = null,
    Func<IReadOnlyList<DriveSample>>? readDrives = null,
    Func<HardwareInfo>? readHardware = null,
    Func<long>? readUptimeSec = null) : DeckPluginBase
{
    private readonly TimeSpan _interval = interval ?? TimeSpan.FromSeconds(2);
    private ISystemSampler? _sampler;
    private ITimer? _timer;
    private HardwareInfo _hw = new(null, Environment.ProcessorCount);
    private IReadOnlyList<DriveSample> _drives = [];
    private GpuExtraSample? _gpuExtra;
    private PingSample? _ping;
    private DateTimeOffset _nextGpuAt = DateTimeOffset.MinValue;
    private DateTimeOffset _nextPingAt = DateTimeOffset.MinValue;
    private DateTimeOffset _nextDrivesAt = DateTimeOffset.MinValue;
    private int _busy;
    private int _gpuBusy;
    private int _pingBusy;

    public override PluginManifest Manifest { get; } = new("system", "System & Widgets");
    public override IReadOnlyList<string> StateTopics { get; } = ["system"];

    /// <summary>Opening it twice just brings the existing window forward, so a retry is harmless.</summary>
    public override IReadOnlyList<DeckActionInfo> Actions { get; } =
        [new("system.taskManager", "Task Manager", Idempotent: true)];

    public override Task<ActionResult> ExecuteAsync(string actionId, JsonElement? args, CancellationToken ct)
    {
        if (actionId != "system.taskManager") return Task.FromResult(ActionResult.Fail(ResultCodes.UnknownAction));
        if (openTaskManager is null) return Task.FromResult(ActionResult.Fail(ResultCodes.Unsupported));
        try
        {
            openTaskManager();
            return Task.FromResult(ActionResult.Success());
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            // 1223 = the user said No to the UAC prompt (UAC set to "Always notify").
            Context.CreateLogger("DeckHost.System").LogWarning("Task Manager did not open: {Message}", ex.Message);
            return Task.FromResult(ActionResult.Fail(ResultCodes.Error));
        }
    }

    protected override void OnInitialize()
    {
        try { _hw = (readHardware ?? HardwareInfo.Read)(); }
        catch (Exception) { _hw = new(null, Environment.ProcessorCount); }

        try
        {
            _sampler = createSampler();
            _sampler.Sample(); // prime rate counters
        }
        catch (Exception ex)
        {
            Context.CreateLogger("DeckHost.System").LogWarning("Telemetry unavailable: {Message}", ex.Message);
            Publish("system", new { available = false });
            return;
        }
        RefreshSlowProbes(Context.Time.GetUtcNow());
        _timer = Context.Time.CreateTimer(_ => Tick(), null, _interval, _interval);
    }

    internal void Tick()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;
        try
        {
            var now = Context.Time.GetUtcNow();
            RefreshSlowProbes(now);
            if (_sampler?.Sample() is not { } s) return;
            var gpu = Volatile.Read(ref _gpuExtra);
            var ping = Volatile.Read(ref _ping);
            var drives = Volatile.Read(ref _drives);
            var uptimeSec = readUptimeSec is not null ? readUptimeSec() : Environment.TickCount64 / 1000;

            Publish("system", new
            {
                available = true,
                cpu = s.CpuPercent,
                cpuName = _hw.CpuName,
                cpuThreads = _hw.CpuThreads,
                cpuGhz = s.CpuGhz,
                ram = s.RamPercent,
                ramUsedGb = s.RamUsedGb,
                ramTotalGb = s.RamTotalGb,
                swapUsedGb = s.SwapUsedGb,
                swapTotalGb = s.SwapTotalGb,
                disk = s.DiskActivePercent,
                netDown = s.NetDownBytesPerSec,
                netUp = s.NetUpBytesPerSec,
                gpu = s.GpuPercent ?? gpu?.UtilPct,
                gpuName = gpu?.Name,
                gpuTempC = gpu?.TempC,
                gpuPowerW = gpu?.PowerW,
                vramUsedGb = gpu?.VramUsedGb ?? s.VramUsedGb,
                vramTotalGb = gpu?.VramTotalGb,
                uptimeSec,
                pingMs = ping?.RttMs,
                pingLossPct = ping?.LossPct,
                drives = drives.Select(d => new { name = d.Name, usedPct = d.UsedPct, usedGb = d.UsedGb, totalGb = d.TotalGb }).ToArray(),
            });
        }
        finally { Volatile.Write(ref _busy, 0); }
    }

    internal void RefreshSlowProbes(DateTimeOffset now)
    {
        if (readDrives is not null && now >= _nextDrivesAt)
        {
            _nextDrivesAt = now + TimeSpan.FromSeconds(30);
            try { Volatile.Write(ref _drives, readDrives()); }
            catch (Exception) { }
        }

        if (gpuProbe is { IsAvailable: true } && now >= _nextGpuAt && Interlocked.Exchange(ref _gpuBusy, 1) == 0)
        {
            _nextGpuAt = now + TimeSpan.FromSeconds(4);
            _ = Task.Run(async () =>
            {
                try
                {
                    var sample = await gpuProbe.SampleAsync(CancellationToken.None);
                    if (sample is not null) Volatile.Write(ref _gpuExtra, sample);
                }
                finally { Volatile.Write(ref _gpuBusy, 0); }
            });
        }

        if (pingProbe is not null && now >= _nextPingAt && Interlocked.Exchange(ref _pingBusy, 1) == 0)
        {
            _nextPingAt = now + TimeSpan.FromSeconds(5);
            _ = Task.Run(async () =>
            {
                try
                {
                    var sample = await pingProbe.ProbeAsync(CancellationToken.None);
                    Volatile.Write(ref _ping, sample);
                }
                finally { Volatile.Write(ref _pingBusy, 0); }
            });
        }
    }

    public override void Dispose()
    {
        _timer?.Dispose();
        _sampler?.Dispose();
    }
}
