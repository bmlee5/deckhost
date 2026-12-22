using System.Net;
using System.Net.Sockets;
using DeckHost.Core.Adb;

namespace DeckHost.Tests;

/// <summary>M1: adb reverse is applied on attach and recovers from external removal, server restart and resume.</summary>
public sealed class AdbTrackerTests
{
    private const string Serial = "R52M70ABCDE";

    private static AdbTracker Track(IPEndPoint endpoint, string? pinned = null) => new(new AdbTrackerOptions
    {
        Endpoint = endpoint,
        AdbPath = null,
        VerifyInterval = TimeSpan.FromMilliseconds(200),
        InitialBackoff = TimeSpan.FromMilliseconds(100),
        MaxBackoff = TimeSpan.FromMilliseconds(400),
        PinnedSerial = () => pinned,
    });

    [Fact]
    public async Task Reverse_is_applied_when_the_tablet_attaches()
    {
        await using var adb = new MockAdbServer();
        await using var tracker = Track(adb.Endpoint);
        tracker.Start();
        await Eventually.TrueAsync(() => tracker.State.Status == AdbStatus.NoDevice);

        adb.SetDevice(Serial, "device");
        await Eventually.TrueAsync(() => tracker.State.Status == AdbStatus.Connected);
        Assert.True(adb.HasReverse(Serial));
        Assert.Equal(Serial, tracker.State.Serial);
    }

    [Fact]
    public async Task Unauthorized_tablet_is_surfaced_and_not_touched()
    {
        await using var adb = new MockAdbServer();
        adb.SetDevice(Serial, "unauthorized");
        await using var tracker = Track(adb.Endpoint);
        tracker.Start();
        await Eventually.TrueAsync(() => tracker.State.Status == AdbStatus.Unauthorized);
        Assert.Equal(0, adb.ForwardCalls);

        adb.SetDevice(Serial, "device"); // user tapped "Allow" on the tablet
        await Eventually.TrueAsync(() => tracker.State.Status == AdbStatus.Connected);
    }

    [Fact]
    public async Task Externally_removed_reverse_is_reapplied_by_the_periodic_check()
    {
        await using var adb = new MockAdbServer();
        adb.SetDevice(Serial, "device");
        await using var tracker = Track(adb.Endpoint);
        tracker.Start();
        await Eventually.TrueAsync(() => adb.HasReverse(Serial));

        adb.ClearReverses();
        await Eventually.TrueAsync(() => adb.HasReverse(Serial), because: "reverse should be re-applied");
        Assert.True(adb.ForwardCalls >= 2);
    }

    [Fact]
    public async Task Adb_server_restart_mid_session_recovers()
    {
        await using var adb = new MockAdbServer();
        adb.SetDevice(Serial, "device");
        await using var tracker = Track(adb.Endpoint);
        tracker.Start();
        await Eventually.TrueAsync(() => tracker.State.Status == AdbStatus.Connected);

        await adb.RestartAsync(TimeSpan.FromMilliseconds(300));
        await Eventually.TrueAsync(() => adb.HasReverse(Serial), timeoutMs: 8000, because: "tracker should reconnect and re-apply");
        await Eventually.TrueAsync(() => tracker.State.Status == AdbStatus.Connected);
    }

    [Fact]
    public async Task Resume_forces_a_reapply()
    {
        await using var adb = new MockAdbServer();
        adb.SetDevice(Serial, "device");
        await using var tracker = Track(adb.Endpoint);
        tracker.Start();
        await Eventually.TrueAsync(() => adb.ForwardCalls == 1);

        tracker.RequestReapply();
        await Eventually.TrueAsync(() => adb.ForwardCalls >= 2);
    }

    [Fact]
    public async Task Several_devices_without_a_pin_are_not_guessed()
    {
        await using var adb = new MockAdbServer();
        adb.SetDevice(Serial, "device");
        adb.SetDevice("emulator-5554", "device");
        await using var tracker = Track(adb.Endpoint);
        tracker.Start();
        await Eventually.TrueAsync(() => tracker.State.Status == AdbStatus.MultipleDevices);
        Assert.Equal(0, adb.ForwardCalls);
    }

    [Fact]
    public async Task Pinned_serial_is_used_among_several_devices()
    {
        await using var adb = new MockAdbServer();
        adb.SetDevice(Serial, "device");
        adb.SetDevice("emulator-5554", "device");
        await using var tracker = Track(adb.Endpoint, pinned: Serial);
        tracker.Start();
        await Eventually.TrueAsync(() => tracker.State.Status == AdbStatus.Connected);
        Assert.True(adb.HasReverse(Serial));
        Assert.False(adb.HasReverse("emulator-5554"));
    }

    [Fact]
    public async Task No_server_and_no_adb_reports_adb_not_found()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var closedPort = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        await using var tracker = Track(new IPEndPoint(IPAddress.Loopback, closedPort));
        tracker.Start();
        await Eventually.TrueAsync(() => tracker.State.Status == AdbStatus.AdbNotFound);
    }

    [Fact]
    public void Device_list_parsing()
    {
        var list = AdbTracker.ParseDevices("R52M70ABCDE\tdevice\nemulator-5554\toffline\n");
        Assert.Equal(2, list.Count);
        Assert.Equal(new AdbDevice("emulator-5554", "offline"), list[1]);
        Assert.Empty(AdbTracker.ParseDevices(""));
    }
}
