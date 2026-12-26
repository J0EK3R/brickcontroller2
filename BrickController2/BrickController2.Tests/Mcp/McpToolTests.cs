using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Ble;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Protocol;
using BrickController2.McpServer.Tools;
using BrickController2.UI.Services.AppIdentifier;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace BrickController2.Tests.Mcp;

public class McpToolTests
{
    private readonly McpBuffers _buffers = new();
    private readonly OutputTracker _outputs = new();
    private readonly Mock<IDeviceManager> _deviceManager = new();
    private readonly ObservableCollection<Device> _devices = [];
    private readonly Mock<IAppIdentifierService> _appId = new();

    public McpToolTests()
    {
        _deviceManager.SetupGet(m => m.Devices).Returns(_devices);
        _deviceManager.Setup(m => m.IsBluetoothOnAsync()).ReturnsAsync(true);
        _appId.Setup(a => a.GetAppId(It.IsAny<int>())).Returns(new byte[] { 0x3B, 0x60, 0xA1 });
    }

    private static ToolArguments Args(string json = "{}") => new(JsonNode.Parse(json)!.AsObject());

    private static Task<JsonObject> Run(IMcpTool tool, string json = "{}") => tool.ExecuteAsync(Args(json), CancellationToken.None);

    private TestDevice AddDevice(string address, int channels = 2, DeviceState state = DeviceState.Connected, string name = "Hub")
    {
        var device = new TestDevice(address, channels, name);
        device.ForceState(state);
        _devices.Add(device);
        return device;
    }

    [Fact]
    public async Task AppInfo_ReportsAppDevicesAndBuffers()
    {
        AddDevice("AA");
        _buffers.Trace.Add(LogLevel.Information, "x", "hello");

        var json = await Run(new AppInfoTool(new FakeEnvironment(), _deviceManager.Object, _buffers.State, _buffers.Trace, _buffers.Ble, new Lazy<IAppIdentifierService>(() => _appId.Object)));

        json["app"]!.GetValue<string>().Should().Be("BrickController2");
        json["version"]!.GetValue<string>().Should().Be("1.2.3");
        json["platform"]!.GetValue<string>().Should().Be("windows");
        json["uptimeSec"]!.GetValue<long>().Should().Be(90);
        json["bluetoothOn"]!.GetValue<bool>().Should().BeTrue();
        json["deviceCount"]!.GetValue<int>().Should().Be(1);
        json["mcp"]!["allowControl"]!.GetValue<bool>().Should().BeFalse();
        json["mcp"]!["serverVersion"]!.GetValue<string>().Should().Be(McpServerVersion.Current);
        json["buffers"]!["trace"]!["count"]!.GetValue<int>().Should().Be(1);
        json["buffers"]!["ble"]!["capacity"]!.GetValue<int>().Should().Be(100);
    }

    [Fact]
    public async Task AppInfo_ReportsAppIdentifierPerVendorLength_AndRequestsOnlyThreeBytes()
    {
        var json = await Run(new AppInfoTool(new FakeEnvironment(), _deviceManager.Object, _buffers.State, _buffers.Trace, _buffers.Ble, new Lazy<IAppIdentifierService>(() => _appId.Object)));

        var id = json["appIdentifier"]!;
        id["hex"]!.GetValue<string>().Should().Be("3B60A1");
        id["mouldKing"]!.GetValue<string>().Should().Be("3B60");
        id["jieStar"]!.GetValue<string>().Should().Be("3B60");
        id["powerBox"]!.GetValue<string>().Should().Be("3B60");
        id["caDA"]!.GetValue<string>().Should().Be("3B60A1");
        // A longer request would extend and persist the identifier as a side effect.
        _appId.Verify(a => a.GetAppId(It.Is<int>(n => n != 3)), Times.Never);
    }

    [Fact]
    public async Task AppInfo_AppIdentifierUnavailable_ReportsNull()
    {
        var json = await Run(new AppInfoTool(new FakeEnvironment(), _deviceManager.Object, _buffers.State, _buffers.Trace, _buffers.Ble, new Lazy<IAppIdentifierService>(() => throw new InvalidOperationException())));

        json["appIdentifier"].Should().BeNull();
        json["version"]!.GetValue<string>().Should().Be("1.2.3");
    }

    [Fact]
    public async Task AppInfo_BluetoothQueryFails_ReportsNull()
    {
        _deviceManager.Setup(m => m.IsBluetoothOnAsync()).ThrowsAsync(new InvalidOperationException());

        var json = await Run(new AppInfoTool(new FakeEnvironment(), _deviceManager.Object, _buffers.State, _buffers.Trace, _buffers.Ble, new Lazy<IAppIdentifierService>(() => _appId.Object)));

        json["bluetoothOn"].Should().BeNull();
    }

    [Fact]
    public async Task ListDevices_ReturnsAllDevicesWithState()
    {
        AddDevice("AA", 4, DeviceState.Connected, "One");
        AddDevice("BB", 2, DeviceState.Disconnected, "Two");

        var json = await Run(new ListDevicesTool(_deviceManager.Object));

        var devices = json["devices"]!.AsArray();
        devices.Should().HaveCount(2);
        devices[0]!["name"]!.GetValue<string>().Should().Be("One");
        devices[0]!["state"]!.GetValue<string>().Should().Be("Connected");
        devices[0]!["channels"]!.GetValue<int>().Should().Be(4);
        devices[0]!["id"]!.GetValue<string>().Should().Be("SBrick#AA");
        devices[1]!["state"]!.GetValue<string>().Should().Be("Disconnected");
    }

    [Fact]
    public async Task GetDevice_ReturnsSettingsAndLastTelegrams()
    {
        AddDevice("AA");
        _buffers.Ble.Record("AA", BleDirection.Tx, BleKind.Write, new byte[] { 1, 2, 3 });
        _buffers.Ble.Record("AA", BleDirection.Rx, BleKind.Notify, new byte[] { 9 });

        var json = await Run(new GetDeviceTool(_deviceManager.Object, _buffers.Ble), """{"id":"SBrick#AA"}""");

        json["id"]!.GetValue<string>().Should().Be("SBrick#AA");
        json["settings"]!.AsArray().Should().BeEmpty();
        json["lastTx"]!["hex"]!.GetValue<string>().Should().Be("010203");
        json["lastRx"]!["hex"]!.GetValue<string>().Should().Be("09");
        json["txCount"]!.GetValue<long>().Should().Be(1);
        json["rxCount"]!.GetValue<long>().Should().Be(1);
    }

    [Fact]
    public async Task GetDevice_UnknownId_IsToolError()
    {
        var act = () => Run(new GetDeviceTool(_deviceManager.Object, _buffers.Ble), """{"id":"nope"}""");

        await act.Should().ThrowAsync<McpToolException>().WithMessage("*nope*");
    }

    [Fact]
    public async Task GetDevice_MissingId_IsArgumentError()
    {
        var act = () => Run(new GetDeviceTool(_deviceManager.Object, _buffers.Ble));

        await act.Should().ThrowAsync<McpArgumentException>();
    }

    [Fact]
    public async Task GetTrace_FiltersByLevelSourceAndText_AndPolls()
    {
        _buffers.Trace.Add(LogLevel.Debug, "log", "noise");
        _buffers.Trace.Add(LogLevel.Information, "device", "Hub connected");
        _buffers.Trace.Add(LogLevel.Error, "log", "Hub exploded");
        var tool = new GetTraceTool(_buffers.Trace);

        var all = await Run(tool);
        var errors = await Run(tool, """{"minLevel":"error"}""");
        var device = await Run(tool, """{"source":"dev"}""");
        var text = await Run(tool, """{"contains":"HUB"}""");

        all["entries"]!.AsArray().Should().HaveCount(3);
        all["nextCursor"]!.GetValue<long>().Should().Be(4);
        errors["entries"]!.AsArray().Should().ContainSingle().Which!["message"]!.GetValue<string>().Should().Be("Hub exploded");
        device["entries"]!.AsArray().Should().ContainSingle();
        text["entries"]!.AsArray().Should().HaveCount(2);

        _buffers.Trace.Add(LogLevel.Warning, "log", "new");
        var next = await Run(tool, """{"since":4}""");
        next["entries"]!.AsArray().Should().ContainSingle().Which!["level"]!.GetValue<string>().Should().Be("warn");
    }

    [Fact]
    public async Task GetTrace_ReportsDroppedWhenBufferWrapped()
    {
        for (var i = 0; i < 150; i++) _buffers.Trace.Add(LogLevel.Information, "log", $"m{i}"); // capacity is 100

        var json = await Run(new GetTraceTool(_buffers.Trace), """{"since":1,"max":500}""");

        json["dropped"]!.GetValue<long>().Should().Be(50);
        json["oldestSeq"]!.GetValue<long>().Should().Be(51);
        json["entries"]!.AsArray().Should().HaveCount(100);
    }

    [Theory]
    [InlineData("""{"max":0}""")]
    [InlineData("""{"max":501}""")]
    [InlineData("""{"max":"x"}""")]
    [InlineData("""{"since":-1}""")]
    [InlineData("""{"minLevel":"loud"}""")]
    public async Task GetTrace_InvalidArguments_AreRejected(string json)
    {
        var act = () => Run(new GetTraceTool(_buffers.Trace), json);

        await act.Should().ThrowAsync<McpArgumentException>();
    }

    [Fact]
    public async Task GetTrace_LargeAnswerIsCutAndCursorStaysCorrect()
    {
        var text = new string('x', 5000);
        for (var i = 0; i < 100; i++) _buffers.Trace.Add(LogLevel.Information, "log", text);

        var first = await Run(new GetTraceTool(_buffers.Trace), """{"max":100}""");

        var returned = first["entries"]!.AsArray().Count;
        returned.Should().BeLessThan(100).And.BeGreaterThan(0);
        first.ToJsonString().Length.Should().BeLessThan(ToolJson.MaxResponseChars + 10_000);
        first["nextCursor"]!.GetValue<long>().Should().Be(returned + 1);
    }

    [Fact]
    public async Task ClearTrace_EmptiesBufferAndReturnsCount()
    {
        _buffers.Trace.Add(LogLevel.Information, "log", "a");
        _buffers.Trace.Add(LogLevel.Information, "log", "b");

        var json = await Run(new ClearTraceTool(_buffers.Trace));

        json["cleared"]!.GetValue<int>().Should().Be(2);
        _buffers.Trace.Entries.Count.Should().Be(0);
    }

    [Fact]
    public void PollingTools_AreNotAudited()
    {
        new GetTraceTool(_buffers.Trace).IsAudited.Should().BeFalse();
        new GetBleTrafficTool(_buffers.Ble, _deviceManager.Object, new TransmitterCheck(_deviceManager.Object, TimeProvider.System)).IsAudited.Should().BeFalse();
    }

    [Fact]
    public async Task GetBleTraffic_FiltersAndResolvesDeviceIds()
    {
        AddDevice("AA");
        AddDevice("BB");
        var guid = Guid.NewGuid();
        _buffers.Ble.Record("AA", BleDirection.Tx, BleKind.Write, new byte[] { 0xAB, 0xCD }, guid);
        _buffers.Ble.Record("BB", BleDirection.Tx, BleKind.WriteNoResponse, new byte[] { 1 }, guid);
        _buffers.Ble.Record("AA", BleDirection.Rx, BleKind.Notify, new byte[] { 2 }, guid);
        _buffers.Ble.Record(null, BleDirection.Tx, BleKind.Advertise, new byte[] { 3 }, manufacturerId: 0xFFF0);
        var tool = new GetBleTrafficTool(_buffers.Ble, _deviceManager.Object, new TransmitterCheck(_deviceManager.Object, TimeProvider.System));

        var all = await Run(tool);
        var forAa = await Run(tool, """{"deviceId":"SBrick#AA"}""");
        var rx = await Run(tool, """{"direction":"rx"}""");
        var noResponse = await Run(tool, """{"kind":"write_no_response"}""");

        var first = all["entries"]!.AsArray()[0]!;
        first["deviceId"]!.GetValue<string>().Should().Be("SBrick#AA");
        first["hex"]!.GetValue<string>().Should().Be("ABCD");
        first["kind"]!.GetValue<string>().Should().Be("write");
        first["direction"]!.GetValue<string>().Should().Be("tx");
        first["characteristic"]!.GetValue<string>().Should().Be(guid.ToString());
        all["entries"]!.AsArray()[3]!["manufacturerId"]!.GetValue<ushort>().Should().Be(0xFFF0);
        all["entries"]!.AsArray()[3]!["deviceId"].Should().BeNull();
        forAa["entries"]!.AsArray().Should().HaveCount(2);
        rx["entries"]!.AsArray().Should().ContainSingle();
        noResponse["entries"]!.AsArray().Should().ContainSingle().Which!["address"]!.GetValue<string>().Should().Be("BB");
    }

    [Fact]
    public async Task GetBleTraffic_LongPayloadIsTruncatedWithFlag()
    {
        _buffers.Ble.Record("AA", BleDirection.Tx, BleKind.Write, new byte[300]);

        var json = await Run(new GetBleTrafficTool(_buffers.Ble, _deviceManager.Object, new TransmitterCheck(_deviceManager.Object, TimeProvider.System)));

        var entry = json["entries"]!.AsArray()[0]!;
        entry["length"]!.GetValue<int>().Should().Be(300);
        entry["truncated"]!.GetValue<bool>().Should().BeTrue();
        entry["hex"]!.GetValue<string>().Should().HaveLength(512);
    }

    [Fact]
    public async Task GetBleTraffic_UnknownDeviceOrKind_IsRejected()
    {
        var tool = new GetBleTrafficTool(_buffers.Ble, _deviceManager.Object, new TransmitterCheck(_deviceManager.Object, TimeProvider.System));

        await ((Func<Task>)(() => Run(tool, """{"deviceId":"nope"}"""))).Should().ThrowAsync<McpToolException>();
        await ((Func<Task>)(() => Run(tool, """{"kind":"bogus"}"""))).Should().ThrowAsync<McpArgumentException>();
    }

    [Fact]
    public async Task GetOutputs_ReportsMcpValuesAndLastTelegram_OnlyForDevicesWithOutputs()
    {
        AddDevice("AA", 2);
        AddDevice("NO", 0, name: "Sensor");
        _outputs.Set("SBrick#AA", 1, 0.5F);
        _buffers.Ble.Record("AA", BleDirection.Tx, BleKind.Write, new byte[] { 7, 7 });

        var json = await Run(new GetOutputsTool(_deviceManager.Object, _buffers.Ble, _outputs));

        var devices = json["devices"]!.AsArray();
        devices.Should().ContainSingle();
        devices[0]!["deviceId"]!.GetValue<string>().Should().Be("SBrick#AA");
        devices[0]!["channels"]![0]!["channel"]!.GetValue<int>().Should().Be(1);
        devices[0]!["channels"]![0]!["value"]!.GetValue<float>().Should().Be(0.5F);
        devices[0]!["channels"]![0]!["source"]!.GetValue<string>().Should().Be("mcp");
        devices[0]!["lastTelegram"]!["hex"]!.GetValue<string>().Should().Be("0707");
    }

    [Fact]
    public async Task StopAll_SetsEveryChannelOfConnectedDevicesToZero()
    {
        var connected = AddDevice("AA", 3);
        var disconnected = AddDevice("BB", 2, DeviceState.Disconnected);
        var noOutputs = AddDevice("CC", 0);

        var json = await Run(new StopAllTool(_deviceManager.Object, _outputs));

        connected.Outputs.Should().Equal((0, 0F), (1, 0F), (2, 0F));
        disconnected.Outputs.Should().BeEmpty();
        noOutputs.Outputs.Should().BeEmpty();
        json["stopped"]!.AsArray().Should().ContainSingle();
        json["errors"]!.AsArray().Should().BeEmpty();
        _outputs.Get("SBrick#AA").Select(c => c.Channel).Should().Equal(0, 1, 2);
    }

    [Fact]
    public async Task StopAll_FailingChannelOrDevice_DoesNotStopTheOthers()
    {
        var failing = AddDevice("AA", 2);
        failing.FailingChannel = 0;
        var good = AddDevice("BB", 2);

        var json = await Run(new StopAllTool(_deviceManager.Object, _outputs));

        good.Outputs.Should().HaveCount(2);
        failing.Outputs.Should().Equal((1, 0F));
        var errors = json["errors"]!.AsArray();
        errors.Should().ContainSingle();
        errors[0]!["deviceId"]!.GetValue<string>().Should().Be("SBrick#AA");
        errors[0]!["error"]!.GetValue<string>().Should().Contain("channel failure");
    }
}
