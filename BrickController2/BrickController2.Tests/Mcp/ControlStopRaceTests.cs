// Interleavings of the emergency stop with writers that arrive while it runs: every window is forced deterministically
// (a hook inside Device.SetOutput or the BLE write), no test depends on timing.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Control;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.Mcp;

/// <summary>
/// The stop gate of the lease manager and the stop sequence of the control session: an output that starts before or during an
/// emergency stop must never keep running, a request after the stop must work again.
/// </summary>
public class ControlStopRaceTests : IDisposable
{
    private const string Drive = "T14407FFF000000000000000W";
    private readonly ControlHarness _h = new();

    public void Dispose() => _h.Dispose();

    // The last value written to a channel (null = never written).
    private static float? Last(ControlTestDevice device, int channel)
        => device.OutputSnapshot().Where(o => o.Channel == channel).Select(o => (float?)o.Value).LastOrDefault();

    private static void AssertStopped(ControlTestDevice device)
    {
        for (var channel = 0; channel < device.NumberOfChannels; channel++)
        {
            (Last(device, channel) ?? 0F).Should().Be(0F, $"channel {channel} of {device.Id} must end at zero");
        }
    }

    // Two driving devices. The hook fires once, at the first zero write to the SECOND device the stop reaches, i.e. when the
    // first one is already zeroed and its lease dropped, and passes that first device to the callback.
    private async Task<(ControlTestDevice A, ControlTestDevice B)> TwoDrivingDevicesAsync(Action<ControlTestDevice> atSecondZero)
    {
        var a = await _h.ConnectedByMcpAsync("AA");
        var b = await _h.ConnectedByMcpAsync("BB");
        foreach (var device in new[] { a, b })
        {
            await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{device.Id}}","outputs":[{"channel":0,"value":0.5}],"ttlMs":10000}""");
        }

        var zeroed = new List<ControlTestDevice>();
        var fired = false;
        foreach (var device in new[] { a, b })
        {
            var self = device;
            self.OnSetOutput = () =>
            {
                if (fired)
                {
                    return;
                }

                if (zeroed.Count > 0 && !zeroed.Contains(self))
                {
                    fired = true;
                    atSecondZero(zeroed[0]);
                }
                else if (!zeroed.Contains(self))
                {
                    zeroed.Add(self);
                }
            };
        }

        return (a, b);
    }

    // Runs the work on another thread and returns its error text (null = it succeeded). The caller thread holds the device
    // lock of the second device only, so work on the first device is not blocked.
    private static string? OnOtherThread(Action work)
    {
        string? error = null;
        var task = Task.Run(() =>
        {
            try
            {
                work();
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
        });
        task.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("the racing request must not wait for the stop");
        return error;
    }

    private string? SetOutputOn(Device device, int channel = 0)
        => OnOtherThread(() => ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{device.Id}}","channel":{{channel}},"value":0.7,"ttlMs":10000}""").GetAwaiter().GetResult());

    [Fact]
    public async Task SetOutput_StartingBetweenTheZeroOfItsDeviceAndTheDropOfTheLeases_IsRefusedAndNothingKeepsRunning()
    {
        string? refusal = null;
        var (a, b) = await TwoDrivingDevicesAsync(first => refusal = SetOutputOn(first));

        _h.Session.EmergencyStop("stop_all", waitForRawStop: false);

        refusal.Should().StartWith("device_busy");
        AssertStopped(a);
        AssertStopped(b);
        _h.Leases.LeaseCount.Should().Be(0);
    }

    [Fact]
    public async Task SetOutputOfANewChannel_DuringTheStop_IsRefusedToo()
    {
        string? refusal = null;
        var (a, b) = await TwoDrivingDevicesAsync(first => refusal = SetOutputOn(first, channel: 2));

        _h.Session.EmergencyStop("stop_all", waitForRawStop: false);

        refusal.Should().StartWith("device_busy");
        AssertStopped(a);
        AssertStopped(b);
        _h.Leases.LeaseCount.Should().Be(0);
    }

    [Fact]
    public async Task SequenceRunStart_DuringTheStop_IsRefusedAndTheChannelStaysAtZero()
    {
        Exception? error = null;
        var (a, b) = await TwoDrivingDevicesAsync(first => OnOtherThread(() =>
        {
            try
            {
                _h.Leases.ApplyRun(first, 1, 0.9F, false, 250, null);
            }
            catch (Exception ex)
            {
                error = ex;
            }
        }));

        _h.Session.EmergencyStop("stop_all", waitForRawStop: false);

        error.Should().BeOfType<OutputRefusedException>();
        AssertStopped(a);
        AssertStopped(b);
        _h.Leases.LeaseCount.Should().Be(0);
    }

    [Fact]
    public async Task RunningSequence_WhoseStopZeroedItsChannel_IsNotWrittenAgain()
    {
        var device = await _h.ConnectedByMcpAsync("AA");
        var token = _h.Leases.ApplyRun(device, 0, 0.5F, false, 250, null);

        _h.Session.EmergencyStop("stop_all", waitForRawStop: false);
        var again = () => _h.Leases.ApplyRun(device, 0, 0.6F, false, 250, token);

        again.Should().Throw<LeaseLostException>();
        _h.Leases.StopRun(device, 0, token).Should().BeFalse();
        AssertStopped(device);
    }

    [Fact]
    public async Task SetOutput_AlreadyPastItsCheckAndBlockedInTheWrite_IsZeroedByTheStopAfterIt()
    {
        var a = await _h.ConnectedByMcpAsync("AA");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        a.OnSetOutput = () =>
        {
            a.OnSetOutput = null;
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(10));
        };

        var set = Task.Run(() => ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{a.Id}}","channel":0,"value":0.7,"ttlMs":10000}""").GetAwaiter().GetResult());
        entered.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        var stop = Task.Run(() => _h.Session.EmergencyStop("stop_all", waitForRawStop: false));
        release.Set();
        await Task.WhenAll(set, stop).WaitAsync(TimeSpan.FromSeconds(10));

        Last(a, 0).Should().Be(0F, "the stop zeroes the device after the write that had passed its check");
        _h.Leases.LeaseCount.Should().Be(0);
    }

    [Fact]
    public async Task SetOutput_DuringTheWaitForTheRawStop_IsRefused()
    {
        var a = await _h.ConnectedByMcpAsync("AA");
        await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{a.Id}}","channel":0,"value":0.5,"ttlMs":10000}""");
        _h.Leases.ArmRawHold(a, 5000, _ => { }); // the stop sends the raw stop telegram and waits for it
        string? refusal = null;
        OutputRefusal? rawRefusal = null;
        OutputRefusal? advertiseRefusal = null;
        _h.Ble.For("AA").OnWrite = (_, _) =>
        {
            _h.Ble.For("AA").OnWrite = null;
            refusal = SetOutputOn(a);
            rawRefusal = _h.Session.CheckRawAllowed(a);
            advertiseRefusal = _h.Session.CheckAdvertiseAllowed();
            return Task.FromResult(true);
        };

        var stop = Task.Run(() => _h.Session.EmergencyStop("stop_all"));
        // A real millisecond per step: the stop thread must reach the write (and the hook) before the fake clock runs through its waits.
        await _h.PumpUntil(() => stop.IsCompleted);
        await stop;

        refusal.Should().StartWith("device_busy");
        rawRefusal!.Code.Should().Be("device_busy");
        advertiseRefusal!.Code.Should().Be("device_busy");
        AssertStopped(a);
        _h.Leases.LeaseCount.Should().Be(0);
    }

    [Fact]
    public async Task RawDrive_StartingDuringTheStop_IsRefusedAndNothingIsWritten()
    {
        string? refusal = null;
        var (a, _) = await TwoDrivingDevicesAsync(first => refusal = OnOtherThread(() =>
            ControlHarness.Run(_h.SendRaw, $$"""{"deviceId":"{{first.Id}}","ascii":"{{Drive}}","holdMs":5000}""").GetAwaiter().GetResult()));

        _h.Session.EmergencyStop("stop_all", waitForRawStop: false);

        refusal.Should().StartWith("device_busy");
        _h.Ble.For("AA").Snapshot().Should().BeEmpty();
        _h.Leases.HoldCount.Should().Be(0);
        AssertStopped(a);
    }

    [Fact]
    public async Task RequestsAfterTheStop_WorkAgain()
    {
        var a = await _h.ConnectedByMcpAsync("AA");
        await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{a.Id}}","channel":0,"value":0.5,"ttlMs":10000}""");

        _h.Session.EmergencyStop("stop_all", waitForRawStop: false);
        _h.Leases.IsStopping.Should().BeFalse();
        await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{a.Id}}","channel":0,"value":0.5,"ttlMs":10000}""");

        Last(a, 0).Should().Be(0.5F);
        _h.Leases.LeaseCount.Should().Be(1);
    }

    [Fact]
    public async Task Gate_IsOpenAgainWhenTheStopThrows()
    {
        var a = await _h.ConnectedByMcpAsync("AA");
        a.ThrowOnChannelCount = new InvalidOperationException("broken device"); // escapes ZeroDevice: the stop itself throws

        var dropped = _h.Session.EmergencyStop("stop_all", waitForRawStop: false);

        dropped.Should().Be(0, "the stop failed (and was logged), it never throws to the caller");
        _h.Leases.IsStopping.Should().BeFalse("a stop that threw must not keep the gate shut");
        a.ThrowOnChannelCount = null;
        await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{a.Id}}","channel":0,"value":0.5,"ttlMs":10000}""");
        Last(a, 0).Should().Be(0.5F);
    }

    [Fact]
    public void Gate_NestedScopesCount_AndDoubleDisposeIsHarmless()
    {
        var outer = _h.Leases.BeginStop();
        var inner = _h.Leases.BeginStop();
        inner.Dispose();
        inner.Dispose();
        _h.Leases.IsStopping.Should().BeTrue("the outer stop is still running");
        outer.Dispose();
        _h.Leases.IsStopping.Should().BeFalse();
    }

    [Fact]
    public async Task SequenceRunStartWithAZeroPoint_DuringTheStop_IsRefused_AndLeavesNoLease()
    {
        var a = await _h.ConnectedByMcpAsync("AA");

        using (_h.Leases.BeginStop())
        {
            var start = () => _h.Leases.ApplyRun(a, 0, 0F, false, 250, null);
            start.Should().Throw<OutputRefusedException>();
        }

        _h.Leases.LeaseCount.Should().Be(0, "a zero point stores a lease too; nothing may be left that drives after the gate reopens");
    }

    [Fact]
    public async Task RequestThatBeganBeforeAStop_IsRefusedAfterTheGateReopened()
    {
        var a = await _h.ConnectedByMcpAsync("AA");
        var began = _h.Leases.StopGeneration;
        var duringStop = 0L;
        using (_h.Leases.BeginStop())
        {
            duringStop = _h.Leases.StopGeneration;
        }

        var set = () => _h.Leases.Apply(a, 0, 0.5F, false, 1000, began);
        var setLate = () => _h.Leases.Apply(a, 0, 0.5F, false, 1000, duringStop);
        var runZero = () => _h.Leases.ApplyRun(a, 0, 0F, false, 250, null, began);
        set.Should().Throw<OutputRefusedException>();
        setLate.Should().Throw<OutputRefusedException>("a request that read its generation while the gate was shut is stale as well");
        runZero.Should().Throw<OutputRefusedException>();
        _h.Session.CheckRawAllowed(a, began)!.Code.Should().Be("device_busy");
        _h.Session.CheckAdvertiseAllowed(began)!.Code.Should().Be("device_busy");
        _h.Leases.LeaseCount.Should().Be(0);

        var fresh = _h.Leases.StopGeneration;
        _h.Leases.Apply(a, 0, 0.5F, false, 1000, fresh).Should().NotBeNull();
        _h.Session.CheckAdvertiseAllowed(fresh).Should().BeNull();
    }

    [Fact]
    public async Task FailedRawStop_ZeroesThroughTheLeaseManager_SoLeasesAndTrackerAreTrue()
    {
        var a = await _h.ConnectedByMcpAsync("AA");
        await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{a.Id}}","channel":0,"value":0.5,"ttlMs":10000}""");
        _h.Ble.For("AA").OnWrite = (_, _) => Task.FromResult(false); // the stop telegram can never be written

        var stop = _h.Raw.SendStopAsync(a, "test");
        await _h.PumpUntil(() => stop.IsCompleted);
        await stop;
        for (var i = 0; i < 400 && _h.Leases.LeaseCount > 0; i++)
        {
            await Task.Delay(5);
        }

        _h.Leases.LeaseCount.Should().Be(0, "the fallback dropped the lease together with the zero write");
        Last(a, 0).Should().Be(0F);
    }

    [Fact]
    public async Task ZeroValues_AreStillWrittenWhileStopping()
    {
        var a = await _h.ConnectedByMcpAsync("AA");

        using (_h.Leases.BeginStop())
        {
            _h.Leases.Apply(a, 0, 0F, false, 1000);
            var start = () => _h.Leases.Apply(a, 0, 0.3F, false, 1000);
            start.Should().Throw<OutputRefusedException>();
        }

        Last(a, 0).Should().Be(0F);
    }

    [Fact]
    public async Task DropAll_NamesTheDevicesOfTheLeasesItDropped()
    {
        var a = await _h.ConnectedByMcpAsync("AA");
        _h.Leases.Apply(a, 0, 0.4F, false, 1000);

        var count = _h.Leases.DropAll(out _, out var leaseDevices);

        count.Should().Be(1);
        leaseDevices.Select(d => d.Id).Should().Equal(a.Id);
    }
}
