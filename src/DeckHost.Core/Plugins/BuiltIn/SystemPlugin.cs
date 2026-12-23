using System.ComponentModel;
using System.Text.Json;
using DeckHost.Core.Platform;
using Microsoft.Extensions.Logging;

namespace DeckHost.Core.Plugins.BuiltIn;

/// <summary>
/// CPU / RAM / disk / network telemetry every 2s on topic "system" (SPEC §3.1), plus system.taskManager (tapping the
/// System card) which opens Windows Task Manager on the PC.
/// </summary>
public sealed class SystemPlugin(Func<ISystemSampler> createSampler, TimeSpan? interval = null, Action? openTaskManager = null) : DeckPluginBase
{
    private readonly TimeSpan _interval = interval ?? TimeSpan.FromSeconds(2);
    private ISystemSampler? _sampler;
    private ITimer? _timer;
    private int _busy;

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
        _timer = Context.Time.CreateTimer(_ => Tick(), null, _interval, _interval);
    }

    internal void Tick()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;
        try
        {
            if (_sampler?.Sample() is not { } s) return;
            Publish("system", new
            {
                available = true,
                cpu = s.CpuPercent,
                ram = s.RamPercent,
                ramUsedGb = s.RamUsedGb,
                ramTotalGb = s.RamTotalGb,
                disk = s.DiskActivePercent,
                netDown = s.NetDownBytesPerSec,
                netUp = s.NetUpBytesPerSec,
            });
        }
        finally { Volatile.Write(ref _busy, 0); }
    }

    public override void Dispose()
    {
        _timer?.Dispose();
        _sampler?.Dispose();
    }
}
