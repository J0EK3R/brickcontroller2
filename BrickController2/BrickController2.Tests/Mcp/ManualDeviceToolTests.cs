// Tests of list_manual_devices and add_manual_devices.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Tools;
using BrickController2.Settings;
using FluentAssertions;
using Moq;
using Xunit;

namespace BrickController2.Tests.Mcp;

/// <summary>
/// The two manual device tools: listing, per device statuses, gate, refusal rules and the call that reaches the device manager.
/// </summary>
public class ManualDeviceToolTests : IDisposable
{
    private readonly ControlHarness _h = new();

    public ManualDeviceToolTests()
    {
        // Three SBrick entries (the test manager creates devices for this type), one BuWizz entry (creates nothing), one unavailable.
        _h.ManualData.AddRange([
            Data(DeviceType.SBrick, "Device2", "Beta"),
            Data(DeviceType.SBrick, "Device1", "Alpha"),
            Data(DeviceType.SBrick, "Device3", "Gamma", vendor: "Zed"),
            Data(DeviceType.BuWizz, "Dev9", "Nine"),
            Data(DeviceType.SBrick, "Hidden", "Hidden", available: false),
        ]);
    }

    public void Dispose() => _h.Dispose();

    private static IDeviceFactoryData Data(DeviceType type, string address, string name, string vendor = "Acme", bool available = true)
    {
        var data = new Mock<IDeviceFactoryData>();
        data.SetupGet(d => d.IsAvailable).Returns(available);
        data.SetupGet(d => d.DeviceType).Returns(type);
        data.SetupGet(d => d.Address).Returns(address);
        data.SetupGet(d => d.Name).Returns(name);
        data.SetupGet(d => d.DeviceData).Returns([1, 2]);
        data.SetupGet(d => d.Settings).Returns(Array.Empty<NamedSetting>());
        data.SetupGet(d => d.VendorName).Returns(vendor);
        data.SetupGet(d => d.DeviceTypeName).Returns(type.ToString());
        return data.Object;
    }

    private static string[] Statuses(JsonObject json) => json["results"]!.AsArray().Select(r => $"{r!["deviceId"]}={r["status"]}").ToArray();

    // ---- list ----

    [Fact]
    public async Task List_ShowsAvailableEntriesInPageOrder_WithExists_AndNeedsNoControl()
    {
        using var off = new ControlHarness(control: false, raw: false);
        _h.AddDevice("Device1");

        var json = await ControlHarness.Run(_h.ListManual);

        json["devices"]!.AsArray().Select(d => d!["deviceId"]!.GetValue<string>()).Should()
            .Equal("BuWizz#Dev9", "SBrick#Device2", "SBrick#Device1", "SBrick#Device3");
        json["devices"]![2]!["exists"]!.GetValue<bool>().Should().BeTrue();
        json["devices"]![1]!["exists"]!.GetValue<bool>().Should().BeFalse();
        json["devices"]![2]!["name"]!.GetValue<string>().Should().Be("Alpha");
        json["total"]!.GetValue<int>().Should().Be(4);
        json["existing"]!.GetValue<int>().Should().Be(1);
        _h.ListManual.IsReadOnly.Should().BeTrue();
    }

    // ---- add ----

    [Fact]
    public async Task Add_ByIds_CreatesWithTheAppsDefaultNames_AndReportsEachDevice()
    {
        var json = await ControlHarness.Run(_h.AddManual, """{"ids":["sbrick#device1","SBrick#Device2"]}""");

        Statuses(json).Should().Equal("SBrick#Device1=added", "SBrick#Device2=added");
        json["added"]!.GetValue<int>().Should().Be(2);
        _h.CreateCalls.Should().Equal("SBrick#Device1:Alpha", "SBrick#Device2:Beta");
        _h.Devices.Select(d => d.Id).Should().BeEquivalentTo("SBrick#Device1", "SBrick#Device2");
        json["results"]![0]!["name"]!.GetValue<string>().Should().Be("Alpha");
    }

    [Fact]
    public async Task Add_MixedIds_OneBadIdDoesNotStopTheOthers()
    {
        _h.AddDevice("Device1");
        _h.CreateCalls.Clear();

        var json = await ControlHarness.Run(_h.AddManual, """{"ids":["SBrick#Device1","Nope#X","SBrick#Hidden","BuWizz#Dev9","SBrick#Device2","SBrick#device2"]}""");

        Statuses(json).Should().Equal("SBrick#Device1=already_exists", "Nope#X=unknown", "SBrick#Hidden=unknown", "BuWizz#Dev9=failed", "SBrick#Device2=added");
        json["added"]!.GetValue<int>().Should().Be(1);
        json["alreadyExisting"]!.GetValue<int>().Should().Be(1);
        json["unknown"]!.GetValue<int>().Should().Be(2);
        json["failed"]!.GetValue<int>().Should().Be(1);
        json["results"]![1]!["message"]!.GetValue<string>().Should().Contain("list_manual_devices");
        _h.CreateCalls.Should().Equal("BuWizz#Dev9:Nine", "SBrick#Device2:Beta"); // the existing device is never touched
    }

    [Fact]
    public async Task Add_ByDeviceType_AddsEveryDeviceOfTheType_AndMergesWithIds()
    {
        var json = await ControlHarness.Run(_h.AddManual, """{"deviceType":"sbrick","ids":["SBrick#Device3"]}""");

        Statuses(json).Should().Equal("SBrick#Device3=added", "SBrick#Device2=added", "SBrick#Device1=added");
    }

    [Fact]
    public async Task Add_UnknownDeviceType_IsRefusedBeforeAnythingIsCreated()
    {
        (await ControlHarness.Fail(_h.AddManual, """{"deviceType":"Nope","ids":["SBrick#Device1"]}""")).Should().StartWith("unknown_device_type").And.Contain("SBrick");
        _h.CreateCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task Add_FailingCreate_IsReportedPerDevice_AndTheRestContinues()
    {
        _h.CreateFailure = new InvalidOperationException("db locked");
        var json = await ControlHarness.Run(_h.AddManual, """{"ids":["SBrick#Device1","BuWizz#Dev9"]}""");

        Statuses(json).Should().Equal("SBrick#Device1=failed", "BuWizz#Dev9=failed");
        json["results"]![0]!["message"]!.GetValue<string>().Should().Contain("db locked");
        _h.CreateCalls.Should().HaveCount(2);
    }

    [Fact]
    public async Task Add_RunningTwice_SecondCallReportsAlreadyExisting()
    {
        await ControlHarness.Run(_h.AddManual, """{"ids":["SBrick#Device1"]}""");
        var second = await ControlHarness.Run(_h.AddManual, """{"ids":["SBrick#Device1"]}""");

        Statuses(second).Should().Equal("SBrick#Device1=already_exists");
        _h.CreateCalls.Should().HaveCount(1);
    }

    [Fact]
    public async Task Add_ParallelCalls_AreSerialisedAndNeverDuplicate()
    {
        var calls = Enumerable.Range(0, 5).Select(_ => ControlHarness.Run(_h.AddManual, """{"deviceType":"SBrick"}""")).ToArray();
        var results = await Task.WhenAll(calls);

        results.Sum(r => r["added"]!.GetValue<int>()).Should().Be(3);
        _h.CreateCalls.Should().HaveCount(3);
        _h.Devices.Should().HaveCount(3);
    }

    [Fact]
    public async Task Add_WhileScanning_IsScanBusy_AndCreatesNothing()
    {
        _h.DeviceManager.SetupGet(m => m.IsScanning).Returns(true);

        (await ControlHarness.Fail(_h.AddManual, """{"ids":["SBrick#Device1"]}""")).Should().StartWith("scan_busy");
        _h.CreateCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task Add_WhileAnMcpScanRuns_IsScanBusy()
    {
        _h.Management.TryBeginScan().Should().BeTrue();

        (await ControlHarness.Fail(_h.AddManual, """{"ids":["SBrick#Device1"]}""")).Should().StartWith("scan_busy");
    }

    [Fact]
    public async Task Add_NeedsAllowControl_AndChecksArguments()
    {
        using var off = new ControlHarness(control: false, raw: false);
        var tool = new AddManualDevicesTool(off.Gate, off.DeviceManager.Object, off.Session, off.Management, new ManualDeviceCatalog(_h.ManualFactory.Object, off.DeviceManager.Object), off.Audit);
        (await ControlHarness.Fail(tool, """{"ids":["SBrick#Device1"]}""")).Should().StartWith("control_disabled");

        (await ControlHarness.Fail(_h.AddManual, "{}")).Should().StartWith("ARG:").And.Contain("ids");
        (await ControlHarness.Fail(_h.AddManual, """{"ids":"SBrick#Device1"}""")).Should().StartWith("ARG:").And.Contain("array");
        (await ControlHarness.Fail(_h.AddManual, """{"ids":[1]}""")).Should().StartWith("ARG:").And.Contain("strings");
        (await ControlHarness.Fail(_h.AddManual, """{"ids":["a"],"extra":1}""")).Should().StartWith("ARG:").And.Contain("Unknown argument");
        _h.CreateCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task Add_Cancelled_StopsAndKeepsWhatWasCreated()
    {
        using var cts = new CancellationTokenSource();
        _h.DeviceManager.Setup(m => m.CreateDeviceAsync(DeviceType.SBrick, It.IsAny<string>(), "Device2", It.IsAny<byte[]>())).Returns(() =>
        {
            _h.AddDevice("Device2");
            cts.Cancel();
            return Task.CompletedTask;
        });

        var ex = await Assert.ThrowsAsync<BrickController2.McpServer.Protocol.McpToolException>(() =>
            _h.AddManual.ExecuteAsync(ControlHarness.Args("""{"ids":["SBrick#Device2","SBrick#Device1"]}"""), cts.Token));

        ex.Message.Should().StartWith("cancelled");
        _h.Devices.Select(d => d.Id).Should().Equal("SBrick#Device2");
    }

    [Fact]
    public void Schemas_AndFlags()
    {
        _h.AddManual.IsReadOnly.Should().BeFalse();
        _h.AddManual.CreateInputSchema()["required"].Should().BeNull();
        _h.AddManual.CreateInputSchema()["properties"]!["ids"]!["items"]!["type"]!.GetValue<string>().Should().Be("string");
        _h.ListManual.CreateInputSchema()["required"].Should().BeNull();
    }
}
