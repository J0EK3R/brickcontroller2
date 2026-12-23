// Tests of scan_devices, rename_device and delete_device.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Protocol;
using FluentAssertions;
using Moq;
using Xunit;

namespace BrickController2.Tests.Mcp;

/// <summary>
/// The three device management tools: gate, arguments, refusal rules, results and failures.
/// </summary>
public class DeviceManagementToolTests : IDisposable
{
    private readonly ControlHarness _h = new();
    private readonly Mock<IDeviceRepository> _repo = new();

    public DeviceManagementToolTests()
    {
        _repo.Setup(r => r.UpdateDeviceAsync(It.IsAny<DeviceType>(), It.IsAny<string>(), It.IsAny<string>())).Returns(Task.CompletedTask);
    }

    public void Dispose() => _h.Dispose();

    private ControlTestDevice Stored(string address = "AA", DeviceState state = DeviceState.Disconnected) => _h.AddDevice(address, state: state, repository: _repo.Object);

    private static string Rename(Device device, string name) => $$"""{"deviceId":"{{device.Id}}","name":{{JsonValue.Create(name)!.ToJsonString()}}}""";

    private static string Id(Device device) => $$"""{"deviceId":"{{device.Id}}"}""";

    // Makes the fake scan add the given devices (address list) and then run until its token is cancelled.
    private void ScanFinds(bool result, params string[] addresses)
    {
        _h.DeviceManager.Setup(m => m.ScanAsync(It.IsAny<CancellationToken>())).Returns<CancellationToken>(async token =>
        {
            foreach (var address in addresses)
            {
                Stored(address);
            }

            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            catch (OperationCanceledException)
            {
                // the scan ends with its token, like the real one
            }

            return result;
        });
    }

    private static Creation CreationUsing(string name, string profileName, string deviceId)
    {
        var creation = new Creation { Id = 1, Name = name };
        var profile = new ControllerProfile { Id = 1, Name = profileName };
        var controllerEvent = new ControllerEvent();
        controllerEvent.ControllerActions.Add(new ControllerAction { DeviceId = deviceId });
        controllerEvent.ControllerActions.Add(new ControllerAction { DeviceId = deviceId });
        profile.ControllerEvents.Add(controllerEvent);
        creation.ControllerProfiles.Add(profile);
        return creation;
    }

    // ---- common ----

    [Fact]
    public async Task AllTools_AreGatedByAllowControl_AndRejectUnknownArguments()
    {
        using var off = new ControlHarness(control: false, raw: false);
        var device = off.AddDevice();
        (await ControlHarness.Fail(off.ScanDevices, "{}")).Should().StartWith("control_disabled");
        (await ControlHarness.Fail(off.RenameDevice, Rename(device, "x"))).Should().StartWith("control_disabled");
        (await ControlHarness.Fail(off.DeleteDevice, Id(device))).Should().StartWith("control_disabled");

        var stored = Stored();
        (await ControlHarness.Fail(_h.ScanDevices, """{"seconds":1}""")).Should().StartWith("ARG:").And.Contain("Unknown argument");
        (await ControlHarness.Fail(_h.RenameDevice, """{"deviceId":"x","name":"y","extra":1}""")).Should().StartWith("ARG:").And.Contain("Unknown argument");
        (await ControlHarness.Fail(_h.DeleteDevice, $$"""{"deviceId":"{{stored.Id}}","confirm":true}""")).Should().StartWith("ARG:").And.Contain("Unknown argument");
    }

    [Fact]
    public void Schemas_HaveTheRequiredFields_AndAreNotReadOnly()
    {
        _h.ScanDevices.CreateInputSchema()["required"].Should().BeNull();
        _h.RenameDevice.CreateInputSchema()["required"]!.AsArray().Select(n => n!.GetValue<string>()).Should().Equal("deviceId", "name");
        _h.DeleteDevice.CreateInputSchema()["required"]!.AsArray().Select(n => n!.GetValue<string>()).Should().Equal("deviceId");
        new[] { _h.ScanDevices.IsReadOnly, _h.RenameDevice.IsReadOnly, _h.DeleteDevice.IsReadOnly }.Should().OnlyContain(r => !r);
    }

    // ---- scan ----

    [Fact]
    public async Task Scan_DefaultDuration_AddsDevices_AndReportsThem()
    {
        Stored("AA");
        ScanFinds(true, "BB", "CC");

        var task = ControlHarness.Run(_h.ScanDevices);
        await _h.Pump(task);
        var json = await task;

        json["durationSeconds"]!.GetValue<int>().Should().Be(8);
        json["added"]!.AsArray().Select(a => a!["address"]!.GetValue<string>()).Should().Equal("BB", "CC");
        json["added"]![0]!["deviceType"]!.GetValue<string>().Should().Be("SBrick");
        json["added"]![0]!["deviceId"]!.GetValue<string>().Should().NotBeNullOrEmpty();
        json["knownBefore"]!.GetValue<int>().Should().Be(1);
        json["total"]!.GetValue<int>().Should().Be(3);
        json["scanOk"]!.GetValue<bool>().Should().BeTrue();
        json["warning"].Should().BeNull();
    }

    [Fact]
    public async Task Scan_ExplicitDuration_EndsAtTheLimit()
    {
        ScanFinds(true);

        var task = ControlHarness.Run(_h.ScanDevices, """{"durationSeconds":2}""");
        _h.Clock.Advance(TimeSpan.FromMilliseconds(1900));
        await Task.Delay(50);
        task.IsCompleted.Should().BeFalse();

        await _h.Pump(task);
        (await task)["durationSeconds"]!.GetValue<int>().Should().Be(2);
    }

    [Theory]
    [InlineData("""{"durationSeconds":0}""")]
    [InlineData("""{"durationSeconds":31}""")]
    [InlineData("""{"durationSeconds":1.5}""")]
    [InlineData("""{"durationSeconds":"5"}""")]
    public async Task Scan_BadDuration_IsAnArgumentError(string json)
    {
        (await ControlHarness.Fail(_h.ScanDevices, json)).Should().StartWith("ARG:");
        _h.DeviceManager.Verify(m => m.ScanAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Scan_WhileScanning_IsScanBusy()
    {
        _h.DeviceManager.SetupGet(m => m.IsScanning).Returns(true);
        (await ControlHarness.Fail(_h.ScanDevices, "{}")).Should().StartWith("scan_busy");
    }

    [Fact]
    public async Task Scan_WhileAnotherMcpScanRuns_IsScanBusy()
    {
        ScanFinds(true);
        var first = ControlHarness.Run(_h.ScanDevices);
        await Task.Delay(50);

        (await ControlHarness.Fail(_h.ScanDevices, "{}")).Should().StartWith("scan_busy");

        await _h.Pump(first);
        await first;
        (await ControlHarness.Fail(_h.ScanDevices, """{"durationSeconds":0}""")).Should().StartWith("ARG:");
    }

    [Fact]
    public async Task Scan_BluetoothOff_IsRefused_AndTheFlagIsFree()
    {
        _h.DeviceManager.Setup(m => m.IsBluetoothOnAsync()).ReturnsAsync(false);
        (await ControlHarness.Fail(_h.ScanDevices, "{}")).Should().StartWith("bluetooth_off");

        _h.DeviceManager.Setup(m => m.IsBluetoothOnAsync()).ReturnsAsync(true);
        ScanFinds(true);
        var task = ControlHarness.Run(_h.ScanDevices);
        await _h.Pump(task);
        (await task)["scanOk"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public async Task Scan_ReturningFalse_KeepsTheAddedDevices_WithAWarning()
    {
        ScanFinds(false, "BB");

        var task = ControlHarness.Run(_h.ScanDevices, """{"durationSeconds":1}""");
        await _h.Pump(task);
        var json = await task;

        json["scanOk"]!.GetValue<bool>().Should().BeFalse();
        json["warning"]!.GetValue<string>().Should().NotBeEmpty();
        json["added"]!.AsArray().Should().HaveCount(1);
    }

    [Fact]
    public async Task Scan_RequestCancelled_AnswersCancelled()
    {
        ScanFinds(true);
        using var cts = new CancellationTokenSource();

        var task = _h.ScanDevices.ExecuteAsync(ControlHarness.Args("{}"), cts.Token);
        await Task.Delay(50);
        cts.Cancel();

        var ex = await Assert.ThrowsAsync<McpToolException>(() => task);
        ex.Message.Should().StartWith("cancelled");
        _h.Management.IsScanning.Should().BeFalse();
    }

    [Fact]
    public async Task Scan_WhileAdvertising_IsAdvertiseBusy()
    {
        await ControlHarness.Run(_h.AdvertiseRaw, """{"manufacturerId":2000,"hex":"AABB"}""");

        (await ControlHarness.Fail(_h.ScanDevices, "{}")).Should().StartWith("advertise_busy");
        _h.Management.IsScanning.Should().BeFalse();
    }

    // ---- rename ----

    [Fact]
    public async Task Rename_TrimsAndStoresTheName()
    {
        var device = Stored();

        var json = await ControlHarness.Run(_h.RenameDevice, Rename(device, "  Crane  "));

        device.Name.Should().Be("Crane");
        json["oldName"]!.GetValue<string>().Should().Be("Hub");
        json["name"]!.GetValue<string>().Should().Be("Crane");
        json["changed"]!.GetValue<bool>().Should().BeTrue();
        _repo.Verify(r => r.UpdateDeviceAsync(DeviceType.SBrick, "AA", "Crane"), Times.Once);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a\tb")]
    public async Task Rename_BadName_IsAnArgumentError(string name)
    {
        var device = Stored();
        (await ControlHarness.Fail(_h.RenameDevice, Rename(device, name))).Should().StartWith("ARG:");
        device.Name.Should().Be("Hub");
    }

    [Fact]
    public async Task Rename_NameLengthLimit_Is100()
    {
        var device = Stored();
        (await ControlHarness.Fail(_h.RenameDevice, Rename(device, new string('x', 101)))).Should().StartWith("ARG:");

        await ControlHarness.Run(_h.RenameDevice, Rename(device, new string('x', 100)));
        device.Name.Should().HaveLength(100);
    }

    [Fact]
    public async Task Rename_SameName_ChangesNothing()
    {
        var device = Stored();

        var json = await ControlHarness.Run(_h.RenameDevice, Rename(device, " Hub "));

        json["changed"]!.GetValue<bool>().Should().BeFalse();
        _repo.Verify(r => r.UpdateDeviceAsync(It.IsAny<DeviceType>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Rename_DuplicateNames_AreAllowed()
    {
        var first = Stored("AA");
        var second = Stored("BB");
        await ControlHarness.Run(_h.RenameDevice, Rename(first, "Same"));
        await ControlHarness.Run(_h.RenameDevice, Rename(second, "Same"));
        second.Name.Should().Be("Same");
    }

    [Fact]
    public async Task Rename_UnknownDevice_IsRefused()
    {
        (await ControlHarness.Fail(_h.RenameDevice, """{"deviceId":"nope","name":"x"}""")).Should().StartWith("unknown_device");
    }

    [Fact]
    public async Task Rename_RepositoryFails_AnswersRenameFailed_AndKeepsTheName()
    {
        var device = Stored();
        _repo.Setup(r => r.UpdateDeviceAsync(It.IsAny<DeviceType>(), It.IsAny<string>(), It.IsAny<string>())).ThrowsAsync(new InvalidOperationException("disk"));

        (await ControlHarness.Fail(_h.RenameDevice, Rename(device, "New"))).Should().StartWith("rename_failed");
        device.Name.Should().Be("Hub");
    }

    // ---- refusals shared by rename and delete ----

    // Prepares a device in a state that rename and delete must refuse, returns the expected code.
    private async Task<(Device Device, string Code)> Blocked(string scenario)
    {
        switch (scenario)
        {
            case "app":
                return (await _h.ConnectedByAppAsync("B1"), "device_in_use");
            case "mcp":
                return (await _h.ConnectedByMcpAsync("B2"), "device_in_use");
            case "connecting":
                return (Stored("B3", DeviceState.Connecting), "device_busy");
            case "disconnecting":
                return (Stored("B4", DeviceState.Disconnecting), "device_busy");
            case "lease":
            {
                var device = await _h.ConnectedByMcpAsync("B5");
                await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{device.Id}}","channel":0,"value":0.3,"ttlMs":9000}""");

                // a lease only exists on a connected device, and the connection is refused first
                return (device, "device_in_use");
            }

            case "rawhold":
            {
                var device = Stored("B6");
                _h.Leases.ArmRawHold(device, 5000, _ => { });
                return (device, "device_busy");
            }

            case "page":
            {
                var device = Stored("B7");
                _h.Probe.InUse = [device.Id];
                return (device, "device_in_use");
            }

            default:
                throw new ArgumentException(scenario);
        }
    }

    [Theory]
    [InlineData("app")]
    [InlineData("mcp")]
    [InlineData("connecting")]
    [InlineData("disconnecting")]
    [InlineData("lease")]
    [InlineData("rawhold")]
    [InlineData("page")]
    public async Task RenameAndDelete_AreRefused_WhenTheDeviceIsNotQuiet(string scenario)
    {
        var (device, code) = await Blocked(scenario);
        var name = device.Name;

        (await ControlHarness.Fail(_h.RenameDevice, Rename(device, "New"))).Should().StartWith(code);
        (await ControlHarness.Fail(_h.DeleteDevice, Id(device))).Should().StartWith(code);

        device.Name.Should().Be(name);
        _h.Devices.Should().Contain(device);
    }

    [Fact]
    public async Task RenameAndDelete_DuringAScan_AreScanBusy()
    {
        var device = Stored();
        _h.DeviceManager.SetupGet(m => m.IsScanning).Returns(true);

        (await ControlHarness.Fail(_h.RenameDevice, Rename(device, "New"))).Should().StartWith("scan_busy");
        (await ControlHarness.Fail(_h.DeleteDevice, Id(device))).Should().StartWith("scan_busy");
    }

    [Fact]
    public async Task RenameAndDelete_DuringAnMcpScan_AreScanBusy()
    {
        var device = Stored();
        ScanFinds(true);
        var scan = ControlHarness.Run(_h.ScanDevices);
        await Task.Delay(50);

        (await ControlHarness.Fail(_h.RenameDevice, Rename(device, "New"))).Should().StartWith("scan_busy");
        (await ControlHarness.Fail(_h.DeleteDevice, Id(device))).Should().StartWith("scan_busy");

        await _h.Pump(scan);
        await scan;
    }

    // ---- delete ----

    [Fact]
    public async Task Delete_RemovesTheDevice_WithoutReferences()
    {
        var device = Stored();

        var json = await ControlHarness.Run(_h.DeleteDevice, Id(device));

        json["deleted"]!.GetValue<bool>().Should().BeTrue();
        json["name"]!.GetValue<string>().Should().Be("Hub");
        json["referencedBy"]!.AsArray().Should().BeEmpty();
        json["note"].Should().BeNull();
        _h.Devices.Should().NotContain(device);
        _h.DeviceManager.Verify(m => m.DeleteDeviceAsync(device), Times.Once);
        _h.Dispatcher.Calls.Should().Be(1);
    }

    [Fact]
    public async Task Delete_UnknownDevice_IsRefused()
    {
        (await ControlHarness.Fail(_h.DeleteDevice, """{"deviceId":"nope"}""")).Should().StartWith("unknown_device");
    }

    [Fact]
    public async Task Delete_ReferencedByACreation_DeletesAnyway_AndListsTheReference()
    {
        var device = Stored();
        var creation = CreationUsing("My Car", "Drive", device.Id);
        _h.CreationList.Add(creation);

        var json = await ControlHarness.Run(_h.DeleteDevice, Id(device));

        var refs = json["referencedBy"]!.AsArray();
        refs.Should().HaveCount(1, "two actions of one profile give one distinct entry");
        refs[0]!["creation"]!.GetValue<string>().Should().Be("My Car");
        refs[0]!["profile"]!.GetValue<string>().Should().Be("Drive");
        json["note"]!.GetValue<string>().Should().Contain("Missing");
        _h.Devices.Should().NotContain(device);
        creation.ControllerProfiles[0].ControllerEvents[0].ControllerActions.Should().OnlyContain(a => a.DeviceId == device.Id, "no cascade");
    }

    [Fact]
    public async Task Delete_CoreFails_AnswersDeleteFailed_AndTheDeviceStays()
    {
        var device = Stored();
        _h.DeviceManager.Setup(m => m.DeleteDeviceAsync(It.IsAny<Device>())).ThrowsAsync(new InvalidOperationException("disk"));

        (await ControlHarness.Fail(_h.DeleteDevice, Id(device))).Should().StartWith("delete_failed");
        _h.Devices.Should().Contain(device);
    }

    [Fact]
    public async Task Delete_UiUnavailable_AnswersUiUnavailable()
    {
        var device = Stored();
        _h.Dispatcher.Unavailable = true;

        (await ControlHarness.Fail(_h.DeleteDevice, Id(device))).Should().StartWith("ui_unavailable");
        _h.Devices.Should().Contain(device);
    }
}
