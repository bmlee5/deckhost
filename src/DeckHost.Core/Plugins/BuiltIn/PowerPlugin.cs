using System.Text.Json;
using DeckHost.Core.Platform;

namespace DeckHost.Core.Plugins.BuiltIn;

/// <summary>
/// Lock / Sleep / Display Off (SPEC §3.5), all behind host-enforced two-step confirmation.
/// SLEEP is offered only with S3; Modern Standby machines get DISPLAY OFF (lock + monitor off) instead.
/// Before sleeping, "asleep" is published so the tablet can show PC ASLEEP instead of a generic Offline.
/// </summary>
public sealed class PowerPlugin(IPowerApi power, TimeSpan? sleepDelay = null) : DeckPluginBase
{
    private readonly TimeSpan _sleepDelay = sleepDelay ?? TimeSpan.FromMilliseconds(600);
    private volatile bool _asleep;

    public override PluginManifest Manifest { get; } = new("power", "Power");
    public override IReadOnlyList<string> StateTopics { get; } = ["power"];
    public override IReadOnlyList<DeckActionInfo> Actions { get; } =
    [
        new("power.lock", "Lock PC", RequiresConfirm: true),
        new("power.sleep", "Sleep", RequiresConfirm: true),
        new("power.displayOff", "Display off", RequiresConfirm: true),
    ];

    private bool SleepSupported => power.Capabilities.S3Supported;

    protected override void OnInitialize() => PublishState();

    public override Task<ActionResult> ExecuteAsync(string actionId, JsonElement? args, CancellationToken ct)
    {
        switch (actionId)
        {
            case "power.lock":
                power.Lock();
                return Task.FromResult(ActionResult.Success());

            case "power.displayOff":
                if (SleepSupported) return Task.FromResult(ActionResult.Fail(ResultCodes.Unsupported));
                power.DisplayOff();
                return Task.FromResult(ActionResult.Success());

            case "power.sleep":
                if (!SleepSupported) return Task.FromResult(ActionResult.Fail(ResultCodes.Unsupported));
                _asleep = true;
                PublishState();
                // Return the result first, then sleep: SetSuspendState only returns after the PC wakes.
                _ = Task.Run(async () =>
                {
                    await Task.Delay(_sleepDelay);
                    if (!power.Sleep()) OnResumed();
                });
                return Task.FromResult(ActionResult.Success());

            default:
                return Task.FromResult(ActionResult.Fail(ResultCodes.UnknownAction));
        }
    }

    /// <summary>Called by the Tray on power resume.</summary>
    public void OnResumed()
    {
        if (!_asleep) return;
        _asleep = false;
        PublishState();
    }

    private void PublishState() => Publish("power", new
    {
        sleep = SleepSupported,
        displayOff = !SleepSupported,
        modernStandby = power.Capabilities.ModernStandby,
        asleep = _asleep,
    });
}
