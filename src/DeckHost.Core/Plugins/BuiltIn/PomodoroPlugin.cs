using System.Text.Json;

namespace DeckHost.Core.Plugins.BuiltIn;

public sealed record PomodoroSettings(int WorkMinutes = 25, int BreakMinutes = 5);

/// <summary>
/// Host-owned Pomodoro (SPEC §3.5): the timer lives on the PC, so it survives tablet disconnects.
/// The client renders the countdown from <c>endsAt</c> and the ping clock; the host only publishes on changes.
/// Work → break starts automatically; break → idle. Each completion bumps <c>alertSeq</c> (tablet flash)
/// and raises a Windows notification.
/// </summary>
public sealed class PomodoroPlugin(Func<PomodoroSettings> settings) : DeckPluginBase
{
    private readonly object _gate = new();
    private string _phase = "idle";          // idle | work | break
    private bool _running;
    private DateTimeOffset _endsAt;
    private TimeSpan _remaining;
    private int _completed;
    private int _alertSeq;
    private string? _alertKind;
    private DateOnly _countDay;
    private ITimer? _timer;
    private ITimer? _dayTimer;

    public override PluginManifest Manifest { get; } = new("pomodoro", "Pomodoro");
    public override IReadOnlyList<string> StateTopics { get; } = ["pomodoro"];
    public override IReadOnlyList<DeckActionInfo> Actions { get; } =
    [
        new("pomodoro.toggle", "Focus"),
        new("pomodoro.reset", "Reset", Idempotent: true),
        new("pomodoro.skip", "Skip"),
    ];

    protected override void OnInitialize()
    {
        _countDay = Today();
        _remaining = Work;
        PublishState();
        _dayTimer = Context.Time.CreateTimer(_ => CheckDayRoll(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    public void RefreshSettings()
    {
        lock (_gate)
        {
            if (_phase == "idle") _remaining = Work;
            PublishState();
        }
    }

    private void CheckDayRoll()
    {
        lock (_gate)
        {
            if (Today() == _countDay) return;
            PublishState();
        }
    }

    private TimeSpan Work => TimeSpan.FromMinutes(Math.Clamp(settings().WorkMinutes, 1, 180));
    private TimeSpan Break => TimeSpan.FromMinutes(Math.Clamp(settings().BreakMinutes, 1, 60));

    public override Task<ActionResult> ExecuteAsync(string actionId, JsonElement? args, CancellationToken ct)
    {
        lock (_gate)
        {
            var now = Context.Time.GetUtcNow();
            switch (actionId)
            {
                case "pomodoro.toggle":
                    if (_phase == "idle") StartPhase("work", Work, now);
                    else if (_running)
                    {
                        _remaining = Max0(_endsAt - now);
                        _running = false;
                        _timer?.Dispose();
                    }
                    else StartPhase(_phase, _remaining, now);
                    break;
                case "pomodoro.reset":
                    _timer?.Dispose();
                    _phase = "idle";
                    _running = false;
                    _remaining = Work;
                    break;
                case "pomodoro.skip":
                    if (_phase == "idle") return Task.FromResult(ActionResult.Success());
                    CompletePhase(now, notify: false);
                    break;
                default:
                    return Task.FromResult(ActionResult.Fail(ResultCodes.UnknownAction));
            }
            PublishState();
        }
        return Task.FromResult(ActionResult.Success());
    }

    private void StartPhase(string phase, TimeSpan duration, DateTimeOffset now)
    {
        _phase = phase;
        _running = true;
        _remaining = duration;
        _endsAt = now + duration;
        _timer?.Dispose();
        _timer = Context.Time.CreateTimer(_ => OnTimer(), null, duration, Timeout.InfiniteTimeSpan);
    }

    private void OnTimer()
    {
        lock (_gate)
        {
            if (!_running) return;
            var now = Context.Time.GetUtcNow();
            if (now < _endsAt) return;
            CompletePhase(now, notify: true);
            PublishState();
        }
    }

    private void CompletePhase(DateTimeOffset now, bool notify)
    {
        if (_phase == "work")
        {
            RollDay();
            _completed++;
            _alertKind = "workDone";
            StartPhase("break", Break, now);
            if (notify) Context.Notifier.Notify("Pomodoro", $"Focus session done. Take a {Break.TotalMinutes:0}-minute break.");
        }
        else
        {
            _alertKind = "breakDone";
            _timer?.Dispose();
            _phase = "idle";
            _running = false;
            _remaining = Work;
            if (notify) Context.Notifier.Notify("Pomodoro", "Break is over.");
        }
        if (notify) _alertSeq++;
    }

    private void RollDay()
    {
        var today = Today();
        if (today == _countDay) return;
        _countDay = today;
        _completed = 0;
    }

    private DateOnly Today() => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(Context.Time.GetUtcNow(), TimeZoneInfo.Local).DateTime);

    private void PublishState()
    {
        RollDay();
        Publish("pomodoro", new
        {
            phase = _phase,
            running = _running,
            endsAt = _running ? _endsAt.ToUnixTimeMilliseconds() : (long?)null,
            remainingMs = (long)(_running ? (_endsAt - Context.Time.GetUtcNow()) : _remaining).TotalMilliseconds,
            workMin = (int)Work.TotalMinutes,
            breakMin = (int)Break.TotalMinutes,
            completedToday = _completed,
            alertSeq = _alertSeq,
            alertKind = _alertKind,
        });
    }

    private static TimeSpan Max0(TimeSpan t) => t < TimeSpan.Zero ? TimeSpan.Zero : t;

    public override void Dispose()
    {
        _dayTimer?.Dispose();
        _timer?.Dispose();
    }
}
