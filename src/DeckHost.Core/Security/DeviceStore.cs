using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using DeckHost.Core.Config;

namespace DeckHost.Core.Security;

public sealed record PairedDevice(string Id, string Name, string TokenHash, DateTimeOffset PairedAt);

/// <summary>
/// Paired tablets. Only the SHA-256 hash of each device token is stored (SPEC §2);
/// the plaintext token exists once, in the pairing reply to the tablet.
/// </summary>
public sealed class DeviceStore
{
    private readonly string _path;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private List<PairedDevice> _devices;

    public DeviceStore(string path, TimeProvider? time = null)
    {
        _path = path;
        _time = time ?? TimeProvider.System;
        _devices = JsonFile.Read<List<PairedDevice>>(path) ?? [];
    }

    /// <summary>Raised after a device is revoked; the server closes its live session.</summary>
    public event Action<string>? DeviceRevoked;
    public event Action? Changed;

    public IReadOnlyList<PairedDevice> List()
    {
        lock (_gate) return _devices.ToArray();
    }

    internal (PairedDevice Device, string Token) Add(string? requestedName)
    {
        var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var device = new PairedDevice(
            Id: Guid.NewGuid().ToString("N"),
            Name: SanitizeName(requestedName),
            TokenHash: Hash(token),
            PairedAt: _time.GetUtcNow());
        lock (_gate)
        {
            _devices.Add(device);
            Save();
        }
        Changed?.Invoke();
        return (device, token);
    }

    public PairedDevice? Authenticate(string? deviceId, string? token)
    {
        if (string.IsNullOrEmpty(deviceId) || string.IsNullOrEmpty(token) || token.Length > 128) return null;
        PairedDevice? device;
        lock (_gate) device = _devices.Find(d => d.Id == deviceId);
        if (device is null) return null;
        var expected = Convert.FromHexString(device.TokenHash);
        var actual = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return CryptographicOperations.FixedTimeEquals(expected, actual) ? device : null;
    }

    public bool Revoke(string deviceId)
    {
        bool removed;
        lock (_gate)
        {
            removed = _devices.RemoveAll(d => d.Id == deviceId) > 0;
            if (removed) Save();
        }
        if (removed)
        {
            DeviceRevoked?.Invoke(deviceId);
            Changed?.Invoke();
        }
        return removed;
    }

    private void Save() => JsonFile.Write(_path, _devices);

    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static string SanitizeName(string? name)
    {
        var clean = new string((name ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (clean.Length == 0) return "Tablet";
        return clean.Length > 32 ? clean[..32] : clean;
    }
}
