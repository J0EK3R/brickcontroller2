// Tests of the MCP outputs extension: decorator of get_outputs, playback observer and module wiring.
// DeviceOutputObservers is static, so the class shares the xunit collection of the other users of it.
using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Ble;
using BrickController2.McpServer.DI;
using BrickController2.McpServer.Hosting;
using BrickController2.McpServer.Outputs;
using BrickController2.McpServer.Protocol;
using BrickController2.McpServer.Tools;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Preferences;
using BrickController2.UI.Services.Translation;
using FluentAssertions;
using Moq;
using Xunit;

namespace BrickController2.Tests.Mcp;

/// <summary>
/// Checks <see cref="PlaybackOutputsToolDecorator"/>, <see cref="PlaybackOutputObserver"/> and <see cref="McpOutputsModule"/>.
/// </summary>
[Collection("DeviceOutputObservers")]
public class McpOutputsTests : IDisposable
{
    // Observer that only keeps the core store alive during a test (like PlaybackOutputObserver does in the app).
    private sealed class KeepAlive : IDeviceOutputObserver
    {
        public void OnOutputChanged(Device device, int channel, float value)
        {
        }
    }

    private readonly McpBuffers _buffers = new();
    private readonly OutputTracker _outputs = new();
    private readonly ObservableCollection<Device> _devices = [];
    private readonly Mock<IDeviceManager> _deviceManager = new();
    private readonly IDisposable _registration = DeviceOutputObservers.Add(new KeepAlive());

    public McpOutputsTests()
    {
        _deviceManager.SetupGet(m => m.Devices).Returns(_devices);
    }

    public void Dispose() => _registration.Dispose();

    private GetOutputsTool Inner() => new(_deviceManager.Object, _buffers.Ble, _outputs);

    private PlaybackOutputsToolDecorator Decorated() => new(Inner(), _deviceManager.Object);

    private TestDevice AddDevice(string address, int channels = 3)
    {
        var device = new TestDevice(address, channels);
        _devices.Add(device);
        return device;
    }

    private static Task<JsonObject> Run(IMcpTool tool, string json = "{}")
        => tool.ExecuteAsync(new ToolArguments(JsonNode.Parse(json)!.AsObject()), CancellationToken.None);

    private static JsonArray Channels(JsonObject result) => result["devices"]![0]!["channels"]!.AsArray();

    [Fact]
    public async Task PlaybackValues_AreReportedWithSourcePlayback()
    {
        var device = AddDevice("AA");
        DeviceOutputObservers.Publish(device, 0, 0.5f);
        DeviceOutputObservers.Publish(device, 2, -2f);

        var channels = Channels(await Run(Decorated()));

        channels.Should().HaveCount(2);
        channels[0]!["channel"]!.GetValue<int>().Should().Be(0);
        channels[0]!["value"]!.GetValue<float>().Should().Be(0.5f);
        channels[0]!["source"]!.GetValue<string>().Should().Be("playback");
        channels[1]!["channel"]!.GetValue<int>().Should().Be(2);
        channels[1]!["value"]!.GetValue<float>().Should().Be(-1f);
        channels[1]!["source"]!.GetValue<string>().Should().Be("playback");
    }

    [Fact]
    public async Task McpOnlyChannel_StaysMcp_AndDifferingMcpValueIsAdded()
    {
        var device = AddDevice("AA");
        DeviceOutputObservers.Publish(device, 0, 0.5f);
        DeviceOutputObservers.Publish(device, 1, 0.25f);
        _outputs.Set(device.Id, 0, 0f);    // differs from the playback value
        _outputs.Set(device.Id, 1, 0.25f); // equal to the playback value
        _outputs.Set(device.Id, 2, 0f);    // only known through MCP

        var channels = Channels(await Run(Decorated()));

        channels.Select(c => c!["channel"]!.GetValue<int>()).Should().Equal(0, 1, 2);
        channels[0]!["source"]!.GetValue<string>().Should().Be("playback");
        channels[0]!["value"]!.GetValue<float>().Should().Be(0.5f);
        channels[0]!["mcpValue"]!.GetValue<float>().Should().Be(0f);
        channels[1]!["source"]!.GetValue<string>().Should().Be("playback");
        channels[1]!.AsObject().ContainsKey("mcpValue").Should().BeFalse();
        channels[2]!["source"]!.GetValue<string>().Should().Be("mcp");
    }

    [Fact]
    public async Task DeviceWithoutPlaybackValues_IsIdenticalToTheInnerToolOutput()
    {
        var device = AddDevice("AA");
        _outputs.Set(device.Id, 1, 0.5f);
        _buffers.Ble.Record("AA", BleDirection.Tx, BleKind.Write, new byte[] { 7, 7 });

        var inner = await Run(Inner());
        var decorated = await Run(Decorated());

        decorated.ToJsonString().Should().Be(inner.ToJsonString());
        decorated["devices"]![0]!["lastTelegram"]!["hex"]!.GetValue<string>().Should().Be("0707");
    }

    [Fact]
    public void DescriptionNamesTheSourceAndTheSliderLimitation_NameIsUnchanged()
    {
        var tool = Decorated();

        tool.Name.Should().Be("get_outputs");
        tool.IsReadOnly.Should().BeTrue();
        tool.Description.Should().Contain("playback").And.Contain("test sliders");
        tool.CreateInputSchema().ToJsonString().Should().Be(Inner().CreateInputSchema().ToJsonString());
    }

    // inner tool that returns a malformed channel list (missing value, non-numeric value, missing channel)
    private sealed class MalformedInner : IMcpTool
    {
        public string Name => "get_outputs";
        public string Description => "x";
        public bool IsReadOnly => true;
        public JsonObject CreateInputSchema() => new();

        public Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
            => Task.FromResult(new JsonObject
            {
                ["devices"] = new JsonArray(new JsonObject
                {
                    ["deviceId"] = "SBrick#AA",
                    ["channels"] = new JsonArray(
                        new JsonObject { ["channel"] = 0 },
                        new JsonObject { ["channel"] = 1, ["value"] = "high" },
                        new JsonObject { ["value"] = 0.5 },
                        new JsonObject { ["channel"] = 2, ["value"] = 0.25 }),
                }),
            });
    }

    [Fact]
    public async Task MalformedInnerEntries_AreIgnored_PlaybackValuesStillReported()
    {
        var device = AddDevice("AA");
        DeviceOutputObservers.Publish(device, 0, 0.5f);

        var channels = Channels(await Run(new PlaybackOutputsToolDecorator(new MalformedInner(), _deviceManager.Object)));

        channels.Select(c => c!["channel"]!.GetValue<int>()).Should().Equal(0, 2);
        channels[0]!["source"]!.GetValue<string>().Should().Be("playback");
        channels[1]!["source"]!.GetValue<string>().Should().Be("mcp");
    }

    [Fact]
    public void Observer_FollowsTheEnabledStateOfTheServer()
    {
        var server = new Mock<IMcpServerService>();
        server.SetupGet(s => s.IsEnabled).Returns(true);
        var observer = new PlaybackOutputObserver(server.Object);
        var before = DeviceOutputObservers.HasObservers; // true: this test class holds a registration

        observer.Start();
        observer.IsRegistered.Should().BeTrue();

        server.SetupGet(s => s.IsEnabled).Returns(false);
        server.Raise(s => s.StatusChanged += null, EventArgs.Empty);
        observer.IsRegistered.Should().BeFalse();

        server.SetupGet(s => s.IsEnabled).Returns(true);
        server.Raise(s => s.StatusChanged += null, EventArgs.Empty);
        observer.IsRegistered.Should().BeTrue();

        observer.Dispose();
        observer.IsRegistered.Should().BeFalse();
        before.Should().BeTrue();
    }

    [Fact]
    public void Observer_StoresValuesOnlyWhileRegistered()
    {
        _registration.Dispose(); // no other observer: the core store is off
        var device = AddDevice("AA");
        var server = new Mock<IMcpServerService>();
        server.SetupGet(s => s.IsEnabled).Returns(false);
        using var observer = new PlaybackOutputObserver(server.Object);
        observer.Start();

        DeviceOutputObservers.Publish(device, 0, 1f);
        DeviceOutputObservers.GetLastValues(device).Should().BeEmpty();

        server.SetupGet(s => s.IsEnabled).Returns(true);
        server.Raise(s => s.StatusChanged += null, EventArgs.Empty);
        DeviceOutputObservers.Publish(device, 0, 1f);
        DeviceOutputObservers.GetLastValues(device).Should().ContainKey(0);
    }

    [Fact]
    public void Module_ReplacesGetOutputsByTheDecorator_WithoutDuplicateNames()
    {
        using var container = BuildContainer();

        var tools = container.Resolve<System.Collections.Generic.IEnumerable<IMcpTool>>().ToArray();

        tools.Where(t => t.Name == "get_outputs").Should().ContainSingle().Which.Should().BeOfType<PlaybackOutputsToolDecorator>();
        container.Resolve<McpToolRegistry>().Tools.Select(t => t.Name).Should().Equal(
            "app_info", "clear_trace", "get_ble_traffic", "get_device", "get_outputs", "get_trace", "list_devices", "stop_all");
        container.Resolve<PlaybackOutputObserver>().IsRegistered.Should().BeFalse(); // server is off by default
    }

    private static IContainer BuildContainer()
    {
        var builder = new ContainerBuilder();
        var devices = new Mock<IDeviceManager>();
        devices.SetupGet(d => d.Devices).Returns([]);
        var preferences = new Mock<IPreferencesService>();
        preferences.Setup(p => p.Get("Enabled", false, "Mcp")).Returns(false);
        preferences.Setup(p => p.Get("Port", 8765, "Mcp")).Returns(8765);
        preferences.Setup(p => p.Get("TraceCapacity", 2000, "Mcp")).Returns(2000);

        builder.RegisterInstance(new Mock<IBluetoothLEService>().Object).As<IBluetoothLEService>();
        builder.RegisterInstance(devices.Object).As<IDeviceManager>();
        builder.RegisterInstance(preferences.Object).As<IPreferencesService>();
        builder.RegisterInstance(new Mock<BrickController2.UI.Services.AppIdentifier.IAppIdentifierService>().Object).As<BrickController2.UI.Services.AppIdentifier.IAppIdentifierService>();
        builder.RegisterInstance(new Mock<IDialogService>().Object).As<IDialogService>();
        builder.RegisterInstance(new Mock<ITranslationService>().Object).As<ITranslationService>();
        builder.RegisterModule<McpServerModule>();
        builder.RegisterModule<McpOutputsModule>();
        return builder.Build();
    }
}
