using System.Security.Cryptography;
using System.Text;

namespace DeckHost.Core.Security;

public enum PairOutcome { Paired, WindowClosed, LockedOut, WrongPin }

public sealed record PairResult(
    PairOutcome Outcome,
    PairedDevice? Device = null,
    string? Token = null,
    int AttemptsLeft = 0,
    DateTimeOffset? LockedUntil = null);

public sealed record PairingState(bool IsOpen, string? Pin, DateTimeOffset? ExpiresAt, DateTimeOffset? LockedUntil);

/// <summary>
/// PIN pairing (SPEC §2): closed until opened in the Tray for 120s; 6-digit PIN;
/// 5 failed PINs (global, across windows) trigger a 15-minute global lockout.
/// </summary>
public sealed class PairingService
{
    public const int MaxFailures = 5;
    public static readonly TimeSpan WindowLength = TimeSpan.FromSeconds(120);
    public static readonly TimeSpan LockoutLength = TimeSpan.FromMinutes(15);

    private readonly DeviceStore _devices;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private string? _pin;
    private DateTimeOffset _expiresAt;
    private DateTimeOffset _lockedUntil;
    private int _failures;

    public PairingService(DeviceStore devices, TimeProvider? time = null)
    {
        _devices = devices;
        _time = time ?? TimeProvider.System;
    }

    public event Action? StateChanged;

    public PairingState State
    {
        get
        {
            lock (_gate)
            {
                var now = _time.GetUtcNow();
                var open = _pin is not null && now < _expiresAt;
                return new PairingState(open, open ? _pin : null, open ? _expiresAt : null,
                    now < _lockedUntil ? _lockedUntil : null);
            }
        }
    }

    /// <summary>Opens a 120s pairing window and returns its PIN, or null while locked out.</summary>
    public string? OpenWindow()
    {
        lock (_gate)
        {
            if (_time.GetUtcNow() < _lockedUntil) return null;
            _pin = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
            _expiresAt = _time.GetUtcNow() + WindowLength;
        }
        StateChanged?.Invoke();
        return _pin;
    }

    public void CloseWindow()
    {
        lock (_gate) _pin = null;
        StateChanged?.Invoke();
    }

    public PairResult TryPair(string? pin, string? deviceName)
    {
        PairResult result;
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            if (now < _lockedUntil)
                return new PairResult(PairOutcome.LockedOut, LockedUntil: _lockedUntil);
            if (_pin is null || now >= _expiresAt)
                return new PairResult(PairOutcome.WindowClosed);

            if (pin is not null && pin.Length == 6 && FixedEquals(pin, _pin))
            {
                _pin = null;
                _failures = 0;
                var (device, token) = _devices.Add(deviceName);
                result = new PairResult(PairOutcome.Paired, device, token);
            }
            else
            {
                _failures++;
                if (_failures >= MaxFailures)
                {
                    _failures = 0;
                    _pin = null;
                    _lockedUntil = now + LockoutLength;
                    result = new PairResult(PairOutcome.LockedOut, LockedUntil: _lockedUntil);
                }
                else
                {
                    result = new PairResult(PairOutcome.WrongPin, AttemptsLeft: MaxFailures - _failures);
                }
            }
        }
        StateChanged?.Invoke();
        return result;
    }

    private static bool FixedEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(a), Encoding.ASCII.GetBytes(b));
}
