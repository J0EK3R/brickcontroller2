using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Ble;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Ble;
using BrickController2.McpServer.Control.Tools;
using BrickController2.McpServer.DI;
using BrickController2.McpServer.Diagnostics;
using BrickController2.McpServer.Protocol;
using BrickController2.McpServer.Tools;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.UI.Services.Background;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Preferences;
using BrickController2.UI.Services.Settings;
using BrickController2.UI.Services.Translation;
using FluentAssertions;
using Moq;
using Xunit;

namespace BrickController2.Tests.Mcp;

/// <summary>
/// Wiring of <see cref="McpControlModule"/> in a real container together with the stage 1 module and a stand-in for the
/// decorator of another block (output playback) on the same tool.
/// </summary>
public class ControlModuleTests
{
    // Mimics the get_outputs decorator of the mcp-outputs block: same condition, registered before the control module.
    private sealed class StandInOutputsDecorator(IMcpTool inner) : ToolDecoratorBase(inner)
    {
        public override async Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
        {
            var json = await Inner.ExecuteAsync(arguments, cancellationToken);
            json["standIn"] = true;
            return json;
        }
    }

    private sealed class OtherDecorator(IBluetoothLEService inner) : IBluetoothLEService
    {
        public IBluetoothLEService Inner { get; } = inner;
        public Task<bool> IsBluetoothLESupportedAsync() => Inner.IsBluetoothLESupportedAsync();
        public Task<bool> IsBluetoothLEAdvertisingSupportedAsync() => Inner.IsBluetoothLEAdvertisingSupportedAsync();
        public Task<bool> IsBluetoothOnAsync() => Inner.IsBluetoothOnAsync();
        public Task<bool> ScanDevicesAsync(Action<ScanResult> scanCallback, CancellationToken token) => Inner.ScanDevicesAsync(scanCallback, token);
        public Task<IBluetoothLEDevice?> GetKnownDeviceAsync(string address) => Inner.GetKnownDeviceAsync(address);
        public IBluetoothLEAdvertiserDevice? CreateBluetoothLEAdvertiserDevice() => Inner.CreateBluetoothLEAdvertiserDevice();
    }

    private static IContainer Build(FakeBleService platform, bool withStandIn = true, bool withControl = true, IRawProfileLookup? lookup = null)
    {
        var builder = new ContainerBuilder();
        var devices = new Mock<IDeviceManager>();
        var manual = new Mock<BrickController2.DeviceManagement.IManualDeviceManager>();
        manual.SetupGet(m => m.FactoryDataList).Returns([]);
        builder.RegisterInstance(manual.Object).As<BrickController2.DeviceManagement.IManualDeviceManager>();
        devices.SetupGet(d => d.Devices).Returns([]);
        devices.Setup(d => d.IsBluetoothOnAsync()).Returns(Task.FromResult(true));
        var preferences = new Mock<IPreferencesService>();
        preferences.Setup(p => p.Get("Port", 8765, "Mcp")).Returns(8765);
        preferences.Setup(p => p.Get("TraceCapacity", 2000, "Mcp")).Returns(2000);

        builder.RegisterInstance(platform).As<IBluetoothLEService>();
        builder.RegisterDecorator<OtherDecorator, IBluetoothLEService>();
        builder.RegisterInstance(devices.Object).As<IDeviceManager>();
        builder.RegisterInstance(preferences.Object).As<IPreferencesService>();
        builder.RegisterInstance(new Mock<BrickController2.UI.Services.AppIdentifier.IAppIdentifierService>().Object).As<BrickController2.UI.Services.AppIdentifier.IAppIdentifierService>();
        builder.RegisterInstance(new Mock<BrickController2.UI.Services.Navigation.INavigationService>().Object).As<BrickController2.UI.Services.Navigation.INavigationService>();
        builder.RegisterInstance(new Mock<BrickController2.CreationManagement.ICreationManager>().Object).As<BrickController2.CreationManagement.ICreationManager>();
        builder.RegisterInstance(new Mock<IDialogService>().Object).As<IDialogService>();
        builder.RegisterInstance(new Mock<ITranslationService>().Object).As<ITranslationService>();
        builder.RegisterInstance(new FakeBackground()).As<IBackgroundService>();
        builder.RegisterInstance(new FakeEnvironment()).As<IAppEnvironment>();
        builder.RegisterInstance(new Mock<BrickController2.PlatformServices.Localization.ILocalizationService>().Object).As<BrickController2.PlatformServices.Localization.ILocalizationService>();
        builder.RegisterModule<McpServerModule>();
        if (withStandIn)
        {
            builder.RegisterDecorator<StandInOutputsDecorator, IMcpTool>(ctx => ctx.ImplementationType == typeof(GetOutputsTool));
        }

        if (withControl)
        {
            builder.RegisterModule<McpControlModule>();
        }

        if (lookup is not null)
        {
            // The MKH4 device type does not exist in this channel, so the profile is injected instead of found by type name.
            builder.RegisterInstance(lookup).As<IRawProfileLookup>();
        }

        return builder.Build();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Module_AddsTheControlToolsOnceAndKeepsTheStageOneTools(bool withStandIn)
    {
        using var container = Build(new FakeBleService(), withStandIn);

        var names = container.Resolve<McpToolRegistry>().Tools.Select(t => t.Name).ToArray();

        names.Should().Equal(
            "add_manual_devices", "advertise_raw", "app_info", "calibrate_output", "clear_trace", "connect_device", "create_sequence", "delete_creation", "delete_device", "delete_sequence", "disconnect_device", "duplicate_sequence",
            "export_creations", "export_sequences", "get_ble_traffic", "get_device", "get_outputs", "get_sequence", "get_trace", "get_ui_state", "import_creations", "import_sequences", "list_creations", "list_devices",
            "list_manual_devices", "list_sequences", "navigate", "rename_creation", "rename_device", "scan_devices", "send_raw", "set_device_settings", "set_output", "start_sequence", "stop_all", "stop_sequence", "update_sequence", "validate_creation");
    }

    [Fact]
    public void Module_IsOptional_StageOneBuildsWithoutIt()
    {
        using var container = Build(new FakeBleService(), withStandIn: false, withControl: false);

        container.Resolve<McpToolRegistry>().Tools.Should().HaveCount(8).And.NotContain(t => t.Name == "calibrate_output");
        container.Resolve<IBluetoothLEService>().Should().BeOfType<TrafficCapturingBluetoothLEService>();
    }

    [Fact]
    public async Task Module_DecoratorsOfTheSameToolBothApply_AndTheControlOneIsOutermost()
    {
        using var container = Build(new FakeBleService());

        var tool = container.Resolve<McpToolRegistry>().Find("get_outputs")!;
        var json = await tool.ExecuteAsync(new ToolArguments(null), CancellationToken.None);

        tool.Should().BeOfType<ControlOutputsToolDecorator>();
        json["standIn"]!.GetValue<bool>().Should().BeTrue("the decorator of the other block still runs");
        container.Resolve<McpToolRegistry>().Find("app_info").Should().BeOfType<ControlAppInfoToolDecorator>();
        container.Resolve<McpToolRegistry>().Find("stop_all").Should().BeOfType<ControlStopAllToolDecorator>();
    }

    [Fact]
    public async Task Module_AppInfoShowsBothSwitchesOffByDefault_AndEveryControlCallFails()
    {
        using var container = Build(new FakeBleService());
        var registry = container.Resolve<McpToolRegistry>();

        var info = await registry.Find("app_info")!.ExecuteAsync(new ToolArguments(null), CancellationToken.None);
        var error = await Assert.ThrowsAsync<McpToolException>(() => registry.Find("connect_device")!.ExecuteAsync(
            new ToolArguments(JsonNode.Parse("""{"deviceId":"x"}""")!.AsObject()), CancellationToken.None));

        info["mcp"]!["allowControl"]!.GetValue<bool>().Should().BeFalse();
        info["mcp"]!["allowRaw"]!.GetValue<bool>().Should().BeFalse();
        error.Message.Should().StartWith("control_disabled");
    }

    [Fact]
    public void Module_BleGateIsTheOutermostDecoratorAndWrapsTheCapture()
    {
        using var container = Build(new FakeBleService());

        var service = container.Resolve<IBluetoothLEService>();

        service.Should().BeOfType<GatedBluetoothLEService>();
        typeof(GatedBluetoothLEService).GetField("_inner", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(service).Should().BeOfType<TrafficCapturingBluetoothLEService>();
    }

    [Fact]
    public async Task Module_TheCaptureStillSeesTheDevicesWritesAndTheRawWritesThroughTheGate()
    {
        var platform = new FakeBleService();
        using var container = Build(platform, lookup: new FixedProfileLookup(new McpServer.Control.Raw.TwProfile()));
        container.Resolve<McpRuntimeState>().CaptureEnabled = true;
        var service = container.Resolve<IBluetoothLEService>();
        IBluetoothLEDevice device;
        using (ConnectionOrigin.BeginMcp(TestIds.Of("AA"), "AA"))
        {
            device = (await service.GetKnownDeviceAsync("AA"))!;
        }

        var services = (await device.ConnectAndDiscoverServicesAsync(false, (_, _) => { }, _ => { }, CancellationToken.None))!;
        var characteristic = services.SelectMany(s => s.Characteristics).First();

        await device.WriteNoResponseAsync(characteristic, System.Text.Encoding.ASCII.GetBytes("T00CW"), CancellationToken.None);
        var wrapper = container.Resolve<ConnectionRegistry>().Get(TestIds.Of("AA"))!.Wrapper!;
        await wrapper.WriteRawAsync([System.Text.Encoding.ASCII.GetBytes("T00EW")], TimeSpan.FromSeconds(1), CancellationToken.None);

        var traffic = container.Resolve<BleTrafficBuffer>().Entries.ReadSince(0, 50, e => e.Kind == BleKind.WriteNoResponse).Entries;
        traffic.Select(e => System.Text.Encoding.ASCII.GetString(e.Item.Data)).Should().Equal("T00CW", "T00EW");
        container.Resolve<ConnectionRegistry>().Get(TestIds.Of("AA"))!.Owner.Should().Be(ConnectionOwner.Mcp);
    }

    [Fact]
    public void Module_AddsTheTwoRowsAtOrders240And250()
    {
        using var container = Build(new FakeBleService());

        var rows = container.Resolve<IEnumerable<ISettingsItem>>().OrderBy(r => r.Order).ToArray();

        rows.Select(r => r.Order).Should().Equal(200, 210, 220, 230, 240, 250);
        rows.Select(r => r.GroupId).Should().OnlyContain(g => g == "MCP");
    }

    [Fact]
    public void Module_ConnectDeviceToolResolvesWithoutAConnectFailureExplainer()
    {
        // Android, iOS and WinUI register no IConnectFailureExplainer: the optional constructor parameter keeps its default
        using var container = Build(new FakeBleService());

        container.IsRegistered<IConnectFailureExplainer>().Should().BeFalse();
        var tool = container.Resolve<IEnumerable<IMcpTool>>().OfType<ConnectDeviceTool>().Single();

        tool.Name.Should().Be("connect_device");
    }

    [Fact]
    public void Module_SessionIsAStartableSingleton()
    {
        using var container = Build(new FakeBleService());

        container.Resolve<ControlSession>().Should().BeSameAs(container.Resolve<ControlSession>());
        container.Resolve<IEnumerable<IStartable>>().Should().Contain(s => s is ControlSession);
        container.Resolve<IUiDispatcher>().Should().BeOfType<MarshalingUiDispatcher>();
        container.Resolve<IUiUsageProbe>().Should().BeOfType<MauiUiUsageProbe>();
        container.Resolve<IUiNavigator>().Should().BeOfType<MauiUiNavigator>();
    }

    [Fact]
    public void Module_DisposingTheContainerStopsWithoutThrowing()
    {
        var container = Build(new FakeBleService());
        container.Resolve<ControlSession>();

        var act = () => container.Dispose();

        act.Should().NotThrow();
    }

    [Fact]
    public void Block_HasNoCompileTimeReferenceToOtherBlocks()
    {
        var assembly = typeof(McpControlModule).Assembly;

        assembly.GetReferencedAssemblies().Select(a => a.Name).Should().NotContain(n => n!.Contains("Mqtt") || n.Contains("MKH4"));
        assembly.GetTypes().Select(t => t.Name).Should().NotContain(n => n.Contains("MKH4") || n.Contains("Mqtt"));
    }
}
