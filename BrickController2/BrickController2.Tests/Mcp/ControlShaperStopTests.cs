// Safety test of the combination "advertising shaper" + "MCP connection ownership / emergency stop" (task 200):
// every device of one address gets its zero telegram, and the shaper keeps that telegram on air for the full hold
// before it frees the set, so a motor cannot keep running after a stop, an emergency stop or a disconnect.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.Tests.PlatformServices.BluetoothLE;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BrickController2.Tests.Mcp;

/// <summary>
/// Two virtual advertising devices of ONE address, driven by MCP leases, share ONE hardware set of a real shaper.
/// </summary>
public class ControlShaperStopTests : IDisposable
{
    private const string Shared = "SH";
    private readonly ControlHarness _h = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly object _lock = new();
    private readonly List<FakeAdvertisingSlot> _slots = [];

    // what each set carried over time: (set number, time in ms, payload or null = off air)
    private readonly List<(int Slot, long At, byte[]? Data)> _timeline = [];
    private readonly AdvertisingShaper _shaper;

    public ControlShaperStopTests()
    {
        // one hardware set (like the CYW43455 of a Raspberry Pi), short dwell so that the test stays fast
        var options = new AdvertisingShaperOptions { MaxSets = 1, Dwell = TimeSpan.FromMilliseconds(40) };
        _shaper = new AdvertisingShaper(CreateSlot, options, NullLogger.Instance);
    }

    public void Dispose()
    {
        _shaper.Dispose();
        _h.Dispose();
    }

    // Slot factory: a fake set that records every change of its payload with the time.
    private IAdvertisingSlot CreateSlot(AdvertisingKind kind)
    {
        var slot = new FakeAdvertisingSlot();
        lock (_lock)
        {
            var number = _slots.Count;
            _slots.Add(slot);
            slot.Changed += () =>
            {
                lock (_lock)
                {
                    _timeline.Add((number, _clock.ElapsedMilliseconds, slot.OnAir?.ToArray()));
                }
            };
        }

        return slot;
    }

    // Connects a virtual device whose telegrams go through the shaper (telegram = id byte + value in percent). The type makes
    // the device ids differ although the address is shared.
    private async Task<ControlTestDevice> ConnectAsync(byte id, DeviceType type)
    {
        var device = _h.AddDevice(Shared, deviceType: type, usesBle: false);
        device.UseAdvertiser(_shaper.CreateStream(), id);
        await ControlHarness.Run(_h.Connect, $$"""{"deviceId":"{{device.Id}}"}""");
        return device;
    }

    // Payloads that were on air, in order, as (time, id, value).
    private List<(long At, byte Id, byte Value)> Aired()
    {
        lock (_lock)
        {
            return _timeline.Where(t => t.Data is { Length: 2 }).Select(t => (t.At, t.Data![0], t.Data[1])).ToList();
        }
    }

    // Total time in ms that a payload with this id and value was on a set (time line replay per set).
    private long TimeOnAir(byte id, byte value)
    {
        lock (_lock)
        {
            long total = 0;
            foreach (var group in _timeline.GroupBy(t => t.Slot))
            {
                var events = group.OrderBy(t => t.At).ToList();
                for (var i = 0; i < events.Count; i++)
                {
                    var matches = events[i].Data is { Length: 2 } d && d[0] == id && d[1] == value;
                    var end = i + 1 < events.Count ? events[i + 1].At : _clock.ElapsedMilliseconds;
                    if (matches)
                    {
                        total += end - events[i].At;
                    }
                }
            }

            return total;
        }
    }

    private string Dump() => string.Join("; ", _timeline.Select(t => $"{t.Slot}@{t.At}:{(t.Data is null ? "off" : BitConverter.ToString(t.Data))}")) + " snapshot=" + System.Text.Json.JsonSerializer.Serialize(_shaper.GetStatus()) + " slots=" + _slots.Count + " calls=" + string.Join(",", _slots.SelectMany(x => x.Calls.ToArray().Select(c => c.Operation)));

    private async Task WaitUntil(Func<bool> condition, int timeoutMs = 10000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < until)
        {
            await Task.Delay(10);
        }

        condition().Should().BeTrue("the condition must hold within " + timeoutMs + " ms" + Environment.NewLine + Dump());
    }

    [Fact]
    public async Task EmergencyStop_ThenDisconnect_EveryDeviceEndsWithItsZeroTelegramOnAirForTheFullHold()
    {
        var first = await ConnectAsync(1, DeviceType.MK4);
        var second = await ConnectAsync(2, DeviceType.MK6);
        foreach (var device in new[] { first, second })
        {
            await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{device.Id}}","outputs":[{"channel":0,"value":0.5}],"ttlMs":10000}""");
        }

        // both are driven: their 50 percent telegrams reach the air
        await WaitUntil(() => Aired().Any(a => a.Id == 1 && a.Value == 50) && Aired().Any(a => a.Id == 2 && a.Value == 50));

        var dropped = _h.Session.EmergencyStop("test");
        dropped.Should().Be(2);
        _h.Leases.LeaseCount.Should().Be(0);
        first.OutputSnapshot().Last(o => o.Channel == 0).Value.Should().Be(0F);
        second.OutputSnapshot().Last(o => o.Channel == 0).Value.Should().Be(0F);

        // the release that follows an emergency stop disconnects both; the handler flushes the zero and holds it
        await ControlHarness.Run(_h.Disconnect, $$"""{"deviceId":"{{first.Id}}"}""");
        await ControlHarness.Run(_h.Disconnect, $$"""{"deviceId":"{{second.Id}}"}""");
        await WaitUntil(() => _slots.All(s => !s.IsActive));

        var aired = Aired();
        foreach (byte id in new byte[] { 1, 2 })
        {
            var own = aired.Where(a => a.Id == id).ToList();
            own.Last().Value.Should().Be(0, $"device {id} must end with the stop telegram");
            // the connect telegram (value 0) comes first; the stop is the first zero after the device was driven
            var firstZero = own.FindIndex(own.FindIndex(a => a.Value == 50), a => a.Value == 0);
            firstZero.Should().BeGreaterThan(0, $"device {id} was driven and then stopped");
            own.Skip(firstZero).Should().OnlyContain(a => a.Value == 0, $"device {id} must not drive again after its zero telegram");
            // the hold is 350 ms; the replay of the time line has a few ms of jitter
            TimeOnAir(id, 0).Should().BeGreaterThanOrEqualTo(300, $"the zero telegram of device {id} must stay on air for the full hold");
        }
    }

    [Fact]
    public async Task SetOutput_StartingDuringTheEmergencyStop_IsRefused_AndTheLastTelegramOnAirIsTheZero()
    {
        var first = await ConnectAsync(1, DeviceType.MK4);
        var second = await ConnectAsync(2, DeviceType.MK6);
        foreach (var device in new[] { first, second })
        {
            await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{device.Id}}","outputs":[{"channel":0,"value":0.5}],"ttlMs":10000}""");
        }

        await WaitUntil(() => Aired().Any(a => a.Id == 1 && a.Value == 50) && Aired().Any(a => a.Id == 2 && a.Value == 50));

        // Forced interleaving (task 201): when the stop reaches its SECOND device, the first one is already zeroed; a set_output
        // for the first device arrives exactly then. It must be refused instead of being dropped without a zero.
        var zeroed = new List<ControlTestDevice>();
        var fired = false;
        string? refusal = null;
        foreach (var device in new[] { first, second })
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
                    var target = zeroed[0];
                    var work = Task.Run(async () =>
                    {
                        try
                        {
                            await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{target.Id}}","channel":0,"value":0.8,"ttlMs":10000}""");
                        }
                        catch (Exception ex)
                        {
                            refusal = ex.Message;
                        }
                    });
                    work.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
                }
                else if (!zeroed.Contains(self))
                {
                    zeroed.Add(self);
                }
            };
        }

        _h.Session.EmergencyStop("stop_all");
        await ControlHarness.Run(_h.Disconnect, $$"""{"deviceId":"{{first.Id}}"}""");
        await ControlHarness.Run(_h.Disconnect, $$"""{"deviceId":"{{second.Id}}"}""");
        await WaitUntil(() => _slots.All(s => !s.IsActive));

        refusal.Should().StartWith("device_busy");
        _h.Leases.LeaseCount.Should().Be(0);
        foreach (byte id in new byte[] { 1, 2 })
        {
            var own = Aired().Where(a => a.Id == id).ToList();
            own.Last().Value.Should().Be(0, $"device {id} must end with the stop telegram");
            own.Should().NotContain(a => a.Value == 80, $"the refused request of device {id} never reached the air");
            TimeOnAir(id, 0).Should().BeGreaterThanOrEqualTo(300, $"the zero telegram of device {id} must stay on air for the full hold");
        }
    }

    [Fact]
    public async Task Disconnect_OfOneDevice_HoldsItsZeroWhileTheSiblingKeepsDriving()
    {
        var first = await ConnectAsync(1, DeviceType.MK4);
        var second = await ConnectAsync(2, DeviceType.MK6);
        foreach (var device in new[] { first, second })
        {
            await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{device.Id}}","outputs":[{"channel":0,"value":0.5}],"ttlMs":10000}""");
        }

        await WaitUntil(() => Aired().Any(a => a.Id == 1 && a.Value == 50) && Aired().Any(a => a.Id == 2 && a.Value == 50));

        await ControlHarness.Run(_h.Disconnect, $$"""{"deviceId":"{{first.Id}}"}""");

        var own = Aired().Where(a => a.Id == 1).ToList();
        own.Last().Value.Should().Be(0, "the disconnected device ends with its stop telegram");
        TimeOnAir(1, 0).Should().BeGreaterThanOrEqualTo(300);
        second.DeviceState.Should().Be(DeviceState.Connected);
        _h.Leases.GetLeases(second.Id).Should().ContainSingle("the sibling keeps its lease");
        await WaitUntil(() => Aired().Count(a => a.Id == 2 && a.Value == 50) >= 2);

        _h.Session.EmergencyStop("cleanup");
        await ControlHarness.Run(_h.Disconnect, $$"""{"deviceId":"{{second.Id}}"}""");
        await WaitUntil(() => _slots.All(s => !s.IsActive));
    }
}
