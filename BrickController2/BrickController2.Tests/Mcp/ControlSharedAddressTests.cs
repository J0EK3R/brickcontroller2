// Tests of the MCP connection bookkeeping for devices that share one address (virtual advertising devices of one phone
// radio, e.g. MK6 / SCM8 / MK4): ownership, control, stops and releases are per device id, never per address.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Ble;
using BrickController2.McpServer.Control.Tools;
using BrickController2.McpServer.Hosting;
using BrickController2.McpServer.Tools;
using FluentAssertions;
using Moq;
using Xunit;

namespace BrickController2.Tests.Mcp;

/// <summary>
/// Several devices of different types on ONE address: all must be connectable, controllable, stoppable and releasable.
/// </summary>
public class ControlSharedAddressTests : IDisposable
{
    private const string Shared = "SH";
    private readonly ControlHarness _h = new();

    public void Dispose() => _h.Dispose();

    /// <summary>
    /// Adds the devices (three advertising ones and one GATT one, all with the same address) and connects each through
    /// <c>connect_device</c>.
    /// </summary>
    private async Task<List<ControlTestDevice>> ConnectFourAsync()
    {
        var devices = new List<ControlTestDevice>
        {
            _h.AddDevice(Shared, deviceType: DeviceType.MK6, usesBle: false),
            _h.AddDevice(Shared, deviceType: DeviceType.JieStarSCM8, usesBle: false),
            _h.AddDevice(Shared, deviceType: DeviceType.MK4, usesBle: false),
            _h.AddDevice(Shared, deviceType: DeviceType.SBrick, usesBle: true),
        };
        foreach (var device in devices)
        {
            await ControlHarness.Run(_h.Connect, $$"""{"deviceId":"{{device.Id}}"}""");
        }

        return devices;
    }

    /// <summary>
    /// Gives every device a running <c>set_output</c> lease on channel 0.
    /// </summary>
    private async Task LeaseAllAsync(IEnumerable<ControlTestDevice> devices)
    {
        foreach (var device in devices)
        {
            await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{device.Id}}","outputs":[{"channel":0,"value":0.5}],"ttlMs":10000}""");
        }
    }

    // The last write of channel 0 must be a zero that follows the non-zero lease value.
    private static void AssertZeroedAfterDriving(ControlTestDevice device)
    {
        var channel0 = device.OutputSnapshot().Where(o => o.Channel == 0).Select(o => o.Value).ToList();
        channel0.Should().Contain(v => v != 0F, $"{device.Id} was driven");
        channel0.Last().Should().Be(0F, $"{device.Id} must get a zero write before its lease is dropped");
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && watch.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Yield();
        }

        condition().Should().BeTrue();
    }

    private static string IdArgs(Device device) => $$"""{"deviceId":"{{device.Id}}"}""";

    [Fact]
    public async Task Connect_AllDevicesOfOneAddressAreConnectedAndOwned()
    {
        var devices = await ConnectFourAsync();

        devices.Should().OnlyContain(d => d.DeviceState == DeviceState.Connected);
        _h.Session.OwnedDeviceIds().Should().BeEquivalentTo(devices.Select(d => d.Id));
        _h.Registry.McpEntries().Should().HaveCount(4);
        devices.Should().OnlyContain(d => _h.Session.GetOwned(d) != null);
    }

    [Fact]
    public async Task SetOutput_EveryDeviceGetsItsOwnLease()
    {
        var devices = await ConnectFourAsync();

        await LeaseAllAsync(devices);

        _h.Leases.LeaseCount.Should().Be(4);
        foreach (var device in devices)
        {
            _h.Leases.GetLeases(device.Id).Should().ContainSingle();
            device.OutputSnapshot().Should().Contain((0, 0.5F));
        }
    }

    public static IEnumerable<object[]> DisconnectOrders() =>
    [
        [new[] { 0, 1, 2, 3 }],
        [new[] { 3, 2, 1, 0 }],
        [new[] { 2, 0, 3, 1 }],
        [new[] { 1, 3, 0, 2 }],
    ];

    [Theory]
    [MemberData(nameof(DisconnectOrders))]
    public async Task Disconnect_InAnyOrder_EveryCallSucceedsAndTheSiblingsStayUsable(int[] order)
    {
        var devices = await ConnectFourAsync();
        await LeaseAllAsync(devices);
        var remaining = devices.ToList();

        foreach (var index in order)
        {
            var device = devices[index];
            var json = await ControlHarness.Run(_h.Disconnect, IdArgs(device));

            json["deviceState"]!.GetValue<string>().Should().Be("Disconnected");
            remaining.Remove(device);
            foreach (var sibling in remaining)
            {
                _h.Session.GetOwned(sibling).Should().NotBeNull($"{sibling.Id} must stay owned after {device.Id} was disconnected");
                var again = await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{sibling.Id}}","outputs":[{"channel":1,"value":0.25}],"ttlMs":5000}""");
                again.Should().NotBeNull();
            }
        }

        _h.Registry.McpEntries().Should().BeEmpty();
        devices.Should().OnlyContain(d => d.DeviceState == DeviceState.Disconnected);
    }

    [Fact]
    public async Task StopAll_ZeroesEveryDeviceAndKeepsTheOwnership()
    {
        var devices = await ConnectFourAsync();
        await LeaseAllAsync(devices);
        var tool = new ControlStopAllToolDecorator(new StopAllTool(_h.DeviceManager.Object, _h.Outputs), _h.Session);

        await ControlHarness.Run(tool);

        foreach (var device in devices)
        {
            AssertZeroedAfterDriving(device);
            _h.Session.GetOwned(device).Should().NotBeNull($"stop_all must not orphan {device.Id}");
        }

        _h.Registry.McpEntries().Should().HaveCount(4);
        _h.Leases.LeaseCount.Should().Be(0);
        foreach (var device in devices)
        {
            (await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{device.Id}}","outputs":[{"channel":0,"value":0.1}],"ttlMs":5000}""")).Should().NotBeNull();
        }
    }

    [Fact]
    public async Task Sleep_ZeroesEveryDeviceOfTheAddress()
    {
        var devices = await ConnectFourAsync();
        await LeaseAllAsync(devices);

        _h.Background.Sleep();

        devices.ForEach(AssertZeroedAfterDriving);
        _h.Leases.LeaseCount.Should().Be(0);
    }

    [Fact]
    public async Task ControlSwitchedOff_ZeroesAndDisconnectsEveryDeviceOfTheAddress()
    {
        var devices = await ConnectFourAsync();
        await LeaseAllAsync(devices);

        _h.Settings.AllowControl = false;
        await WaitFor(() => devices.All(d => d.DeviceState == DeviceState.Disconnected));

        devices.ForEach(AssertZeroedAfterDriving);
        _h.Leases.LeaseCount.Should().Be(0);
        _h.Registry.McpEntries().Should().BeEmpty();
    }

    [Fact]
    public async Task ServerStop_ZeroesAndDisconnectsEveryDeviceOfTheAddress()
    {
        var devices = await ConnectFourAsync();
        await LeaseAllAsync(devices);
        _h.Server.SetupGet(s => s.Status).Returns(new McpServerStatus(McpServerState.Stopped, null, null));

        _h.Server.Raise(s => s.StatusChanged += null, EventArgs.Empty);
        await WaitFor(() => devices.All(d => d.DeviceState == DeviceState.Disconnected));

        devices.ForEach(AssertZeroedAfterDriving);
        _h.Leases.LeaseCount.Should().Be(0);
    }

    [Fact]
    public async Task Dispose_ZeroesEveryDeviceOfTheAddress()
    {
        var devices = await ConnectFourAsync();
        await LeaseAllAsync(devices);

        _h.Session.Dispose();

        devices.ForEach(AssertZeroedAfterDriving);
    }

    [Fact]
    public async Task EmergencyStop_ZeroesALeaseWhoseEntryWasLost()
    {
        var devices = await ConnectFourAsync();
        await LeaseAllAsync(devices);
        // Simulate any bookkeeping bug: the registry forgets the device but its lease lives on.
        var lost = devices[1];
        _h.Registry.Remove(_h.Registry.Get(lost.Id)!);
        _h.Registry.Get(lost.Id).Should().BeNull();

        _h.Session.EmergencyStop("test");

        devices.ForEach(AssertZeroedAfterDriving);
        _h.Leases.LeaseCount.Should().Be(0);
    }

    [Fact]
    public async Task Watchdog_ALostDeviceDoesNotOrphanItsSiblings()
    {
        var devices = await ConnectFourAsync();
        await LeaseAllAsync(devices);

        devices[0].Force(DeviceState.Disconnected);
        await _h.Session.TickAsync();

        _h.Session.GetOwned(devices[0]).Should().BeNull();
        devices.Skip(1).Should().OnlyContain(d => _h.Session.GetOwned(d) != null);
        _h.Leases.GetLeases(devices[0].Id).Should().BeEmpty();
        devices.Skip(1).Should().OnlyContain(d => _h.Leases.GetLeases(d.Id).Count == 1);
    }

    [Fact]
    public async Task Takeover_OnlyTheDeviceTheAppUsesIsReleased()
    {
        var devices = await ConnectFourAsync();
        _h.Probe.InUse = [devices[2].Id];

        await _h.Session.TickAsync();

        devices[2].DeviceState.Should().Be(DeviceState.Disconnected);
        new[] { devices[0], devices[1], devices[3] }.Should().OnlyContain(d => d.DeviceState == DeviceState.Connected && _h.Session.GetOwned(d) != null);
    }

    [Fact]
    public async Task RawStopFailure_ReleasesOnlyThatDevice()
    {
        var devices = await ConnectFourAsync();
        var raised = (Action<Device>)typeof(RawSender).GetField("StopFailed", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_h.Raw)!;

        raised(devices[1]);
        await WaitFor(() => devices[1].DeviceState == DeviceState.Disconnected);

        new[] { devices[0], devices[2], devices[3] }.Should().OnlyContain(d => d.DeviceState == DeviceState.Connected && _h.Session.GetOwned(d) != null);
    }

    [Fact]
    public async Task ConnectDevice_RepeatedCallKeepsThePlanOfThatDevice()
    {
        var first = _h.AddDevice(Shared, deviceType: DeviceType.MK6, usesBle: false);
        var second = _h.AddDevice(Shared, deviceType: DeviceType.JieStarSCM8, usesBle: false);
        await ControlHarness.Run(_h.Connect, $$"""{"deviceId":"{{first.Id}}","channels":[{"channel":0,"type":"servo"}]}""");
        await ControlHarness.Run(_h.Connect, $$"""{"deviceId":"{{second.Id}}","channels":[{"channel":1,"type":"servo"}]}""");

        var again = await ControlHarness.Run(_h.Connect, IdArgs(second));

        again["alreadyConnected"]!.GetValue<bool>().Should().BeTrue();
        _h.Registry.Get(second.Id)!.Plan.Channels.Select(c => c.Channel).Should().Equal(1);
        _h.Registry.Get(first.Id)!.Plan.Channels.Select(c => c.Channel).Should().Equal(0);
    }
}
