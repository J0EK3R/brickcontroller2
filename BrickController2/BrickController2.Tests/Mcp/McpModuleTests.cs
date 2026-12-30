using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Autofac.Extensions.DependencyInjection;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Ble;
using BrickController2.McpServer.DI;
using BrickController2.McpServer.Diagnostics;
using BrickController2.McpServer.Hosting;
using BrickController2.McpServer.Protocol;
using BrickController2.McpServer.Settings;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Preferences;
using BrickController2.UI.Services.Settings;
using BrickController2.UI.Services.Translation;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace BrickController2.Tests.Mcp;

/// <summary>
/// Checks the wiring of <see cref="McpServerModule"/> in a real Autofac container with mocked app services.
/// </summary>
public class McpModuleTests
{
    // A decorator registered before the MCP module (like the USB stick routing), to prove the order.
    private sealed class OtherDecorator(IBluetoothLEService inner) : IBluetoothLEService
    {
        public IBluetoothLEService Inner { get; } = inner;
        public Task<bool> IsBluetoothLESupportedAsync() => Inner.IsBluetoothLESupportedAsync();
        public Task<bool> IsBluetoothLEAdvertisingSupportedAsync() => Inner.IsBluetoothLEAdvertisingSupportedAsync();
        public Task<bool> IsBluetoothOnAsync() => Inner.IsBluetoothOnAsync();
        public Task<bool> ScanDevicesAsync(System.Action<ScanResult> scanCallback, CancellationToken token) => Inner.ScanDevicesAsync(scanCallback, token);
        public Task<IBluetoothLEDevice?> GetKnownDeviceAsync(string address) => Inner.GetKnownDeviceAsync(address);
        public IBluetoothLEAdvertiserDevice? CreateBluetoothLEAdvertiserDevice() => Inner.CreateBluetoothLEAdvertiserDevice();
    }

    private static IContainer BuildContainer(out Mock<IBluetoothLEService> platformBle, McpServerModule? module = null, bool realLoggerFactory = false)
    {
        var builder = new ContainerBuilder();
        if (realLoggerFactory)
        {
            // The same wiring as the app: MAUI puts AddLogging into the service collection, Autofac merges it with its registrations.
            builder.Populate(new ServiceCollection().AddLogging());
        }

        platformBle = new Mock<IBluetoothLEService>();
        var devices = new Mock<IDeviceManager>();
        devices.SetupGet(d => d.Devices).Returns([]);
        var preferences = new Mock<IPreferencesService>();
        preferences.Setup(p => p.Get("Enabled", false, "Mcp")).Returns(false);
        preferences.Setup(p => p.Get("Port", 8765, "Mcp")).Returns(8765);
        preferences.Setup(p => p.Get("TraceCapacity", 2000, "Mcp")).Returns(2000);

        builder.RegisterInstance(platformBle.Object).As<IBluetoothLEService>();
        builder.RegisterDecorator<OtherDecorator, IBluetoothLEService>();
        builder.RegisterInstance(devices.Object).As<IDeviceManager>();
        builder.RegisterInstance(preferences.Object).As<IPreferencesService>();
        builder.RegisterInstance(new Mock<BrickController2.UI.Services.AppIdentifier.IAppIdentifierService>().Object).As<BrickController2.UI.Services.AppIdentifier.IAppIdentifierService>();
        builder.RegisterInstance(new Mock<IDialogService>().Object).As<IDialogService>();
        builder.RegisterInstance(new Mock<ITranslationService>().Object).As<ITranslationService>();
        builder.RegisterInstance(new Mock<BrickController2.PlatformServices.Localization.ILocalizationService>().Object).As<BrickController2.PlatformServices.Localization.ILocalizationService>();
        builder.RegisterModule(module ?? new McpServerModule());
        return builder.Build();
    }

    [Fact]
    public void Module_RegistersAllEightStageOneTools()
    {
        using var container = BuildContainer(out _);

        var names = container.Resolve<McpToolRegistry>().Tools.Select(t => t.Name).ToArray();

        names.Should().Equal("app_info", "clear_trace", "get_ble_traffic", "get_device", "get_outputs", "get_trace", "list_devices", "stop_all");
    }

    [Fact]
    public void Module_DecoratorWrapsTheOtherDecoratorsAndPlatformService()
    {
        using var container = BuildContainer(out var platform);

        var service = container.Resolve<IBluetoothLEService>();

        service.Should().BeOfType<TrafficCapturingBluetoothLEService>();
        platform.Invocations.Should().BeEmpty();
    }

    [Fact]
    public void Module_RegistersFourMcpSettingsRows_AndServerStaysOffByDefault()
    {
        using var container = BuildContainer(out _);

        var rows = container.Resolve<IEnumerable<ISettingsItem>>().ToArray();

        rows.Should().HaveCount(4);
        rows.Select(r => r.GroupId).Should().OnlyContain(g => g == "MCP");
        container.Resolve<IMcpServerService>().Status.State.Should().Be(McpServerState.Stopped);
    }

    [Fact]
    public void Module_RegistersTheGroupSummary_AndItWorksWithoutTheControlSwitches()
    {
        using var container = BuildContainer(out _);

        var summary = container.Resolve<IEnumerable<ISettingsGroupSummary>>().Should().ContainSingle().Subject;

        // the server is off by default and the control module is not part of this container
        summary.Should().BeOfType<McpGroupSummary>();
        summary.GroupId.Should().Be(container.Resolve<IEnumerable<ISettingsItem>>().First().GroupId);
        summary.Summary.Should().NotBeEmpty();
    }

    [Fact]
    public void Module_ServerServiceIsSingleton_AndStartableDoesNotStartWhenDisabled()
    {
        using var container = BuildContainer(out _);

        foreach (var startable in container.Resolve<IEnumerable<IStartable>>())
        {
            startable.Start();
        }

        container.Resolve<IMcpServerService>().Should().BeSameAs(container.Resolve<IMcpServerService>());
        container.Resolve<IMcpServerService>().Status.State.Should().Be(McpServerState.Stopped);
    }

    [Fact]
    public void Module_ServerServiceUsesTheRealNetworkInterfaces_NotAnEmptyAutofacFactory()
    {
        using var container = BuildContainer(out _);

        var source = ((McpServerHostService)container.Resolve<IMcpServerService>()).AddressScanner;

        source.Method.Name.Should().Be(nameof(NetworkAddressProvider.Scan));
    }

    [Fact]
    public void Module_RegistersLoggerProvider()
    {
        using var container = BuildContainer(out _);

        container.Resolve<IEnumerable<ILoggerProvider>>().Should().ContainSingle(p => p is BrickController2.McpServer.Diagnostics.McpLoggerProvider);
    }

    [Fact]
    public void Module_RealLoggerFactory_ResolvesWithoutCircularDependency_AndFeedsTheTrace()
    {
        using var container = BuildContainer(out _, realLoggerFactory: true);

        // LoggerFactory -> McpLoggerProvider -> TraceBuffer -> ...: the provider graph must not lead back to an ILogger.
        var factory = container.Resolve<ILoggerFactory>();
        foreach (var startable in container.Resolve<IEnumerable<IStartable>>())
        {
            startable.Start();
        }

        container.Resolve<McpRuntimeState>().CaptureEnabled = true;
        factory.CreateLogger("module-test").LogError("marker-real-factory");

        container.Resolve<TraceBuffer>().Entries.ReadSince(0, 100).Entries
            .Should().ContainSingle(e => e.Item.Message == "marker-real-factory" && e.Item.Source == "module-test");
    }

    [Fact]
    public void Module_DispatchHook_IsUsedByTheRows_InsteadOfMainThread()
    {
        var dispatched = 0;
        using var container = BuildContainer(out _, new McpServerModule(dispatch: action => { dispatched++; action(); }, copyText: _ => Task.CompletedTask));
        var row = container.Resolve<IEnumerable<ISettingsItem>>().OfType<McpTokenSettingsItem>().Single();

        // RefreshPrefixAsync reports through the dispatcher of the row (on MAUI that is MainThread.BeginInvokeOnMainThread)
        row.RefreshPrefixAsync().GetAwaiter().GetResult();

        dispatched.Should().Be(1);
    }
}
