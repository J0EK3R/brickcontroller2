// Autofac registrations of the MCP diagnostics server (the only hook the platform heads need).
using System;
using System.Threading.Tasks;
using Autofac;
using BrickController2.Extensions;
using BrickController2.McpServer.Access;
using BrickController2.McpServer.Ble;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Diagnostics;
using BrickController2.McpServer.Hosting;
using BrickController2.McpServer.Localization;
using BrickController2.McpServer.Protocol;
using BrickController2.McpServer.Security;
using BrickController2.McpServer.Settings;
using BrickController2.McpServer.Tools;
using BrickController2.PlatformServices.BluetoothLE;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.ApplicationModel.DataTransfer;

namespace BrickController2.McpServer.DI;

/// <summary>
/// Registers everything of the MCP server. The platform heads register it as the LAST module: Autofac applies
/// decorators in registration order, so the traffic capture wraps the BLE service including all other decorators
/// (e.g. the USB stick routing) and sees the real traffic. The server is switched off by default.
/// </summary>
public sealed class McpServerModule : Module
{
    private readonly Action<Action> _dispatch;
    private readonly Func<string, Task> _copyText;

    /// <summary>
    /// Creates the module with the MAUI behaviour (the platform heads use this constructor; the generic
    /// <c>RegisterModule&lt;T&gt;()</c> needs it).
    /// </summary>
    public McpServerModule() : this(null, null)
    {
    }

    /// <summary>
    /// Creates the module. Both parameters are optional hooks for hosts without MAUI Essentials; the platform heads
    /// pass nothing and keep the MAUI behaviour.
    /// </summary>
    /// <param name="dispatch">Runs an action on the UI thread (default: <c>MainThread.BeginInvokeOnMainThread</c>).</param>
    /// <param name="copyText">Puts text on the clipboard (default: <c>Clipboard.Default.SetTextAsync</c>).</param>
    public McpServerModule(Action<Action>? dispatch, Func<string, Task>? copyText)
    {
        _dispatch = dispatch ?? MainThread.BeginInvokeOnMainThread;
        _copyText = copyText ?? (text => Clipboard.Default.SetTextAsync(text));
    }

    /// <inheritdoc />
    protected override void Load(ContainerBuilder builder)
    {
        RegisterCapture(builder);
        RegisterProtocol(builder);
        RegisterTools(builder);
        RegisterSettings(builder);

        // Host and lifecycle. IStartable makes Autofac create the singleton when the container is built.
        builder.RegisterType<EmbedIoMcpHttpHost>().As<IMcpHttpHost>().InstancePerDependency();
        builder.RegisterType<McpServerHostService>().AsSelf().As<IMcpServerService>().As<IStartable>().SingleInstance();
    }

    /// <summary>
    /// Buffers, observers and the BLE decorator.
    /// </summary>
    private static void RegisterCapture(ContainerBuilder builder)
    {
        builder.RegisterInstance(TimeProvider.System).As<TimeProvider>().SingleInstance().IfNotRegistered(typeof(TimeProvider));
        builder.RegisterType<McpRuntimeState>().AsSelf().SingleInstance();
        builder.RegisterType<TransmitterCheck>().AsSelf().SingleInstance();
        builder.RegisterType<TraceBuffer>().AsSelf().SingleInstance();
        builder.RegisterType<BleTrafficBuffer>().AsSelf().SingleInstance();
        builder.RegisterType<OutputTracker>().AsSelf().SingleInstance();
        builder.RegisterType<DebugTraceListener>().AsSelf().SingleInstance();
        builder.RegisterType<DeviceEventsObserver>().AsSelf().SingleInstance();
        builder.RegisterType<UnhandledExceptionObserver>().AsSelf().SingleInstance();

        // The app's ILoggerFactory collects the ILoggerProvider registrations of the container.
        builder.RegisterType<McpLoggerProvider>().As<ILoggerProvider>().SingleInstance();

        builder.RegisterDecorator<TrafficCapturingBluetoothLEService, IBluetoothLEService>();
    }

    /// <summary>
    /// Protocol, authorization and the HTTP endpoint.
    /// </summary>
    private static void RegisterProtocol(ContainerBuilder builder)
    {
        builder.RegisterType<McpToolRegistry>().AsSelf().SingleInstance();
        builder.RegisterType<McpProtocolHandler>().AsSelf().SingleInstance();
        builder.RegisterType<McpHttpEndpoint>().AsSelf().SingleInstance();
        builder.RegisterType<McpAuthenticator>().AsSelf().SingleInstance();
        builder.RegisterType<McpTokenStore>().As<IMcpTokenStore>().SingleInstance();
        builder.RegisterType<MauiSecretStore>().As<ISecretStore>().SingleInstance();
    }

    /// <summary>
    /// The stage 1 tools (every <see cref="IMcpTool"/> registration is offered by the server).
    /// </summary>
    private static void RegisterTools(ContainerBuilder builder)
    {
        builder.RegisterType<MauiAppEnvironment>().As<IAppEnvironment>().SingleInstance();
        builder.RegisterType<AppInfoTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<ListDevicesTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<GetDeviceTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<GetTraceTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<ClearTraceTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<GetBleTrafficTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<GetOutputsTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<StopAllTool>().As<IMcpTool>().SingleInstance();
    }

    /// <summary>
    /// Settings storage and the four rows of the settings page (#317 mechanism, no page code is touched).
    /// Server events come from background threads, so the rows get the UI thread dispatcher.
    /// </summary>
    private void RegisterSettings(ContainerBuilder builder)
    {
        builder.RegisterType<McpSettings>().As<IMcpSettings>().SingleInstance();
        builder.RegisterType<McpTexts>().AsSelf().SingleInstance();

        var dispatch = TypedParameter.From(_dispatch);
        builder.RegisterSettingsItem<McpEnabledSettingsItem>().WithParameter(dispatch);
        builder.RegisterSettingsItem<McpPortSettingsItem>().WithParameter(dispatch);
        builder.RegisterSettingsItem<McpTokenSettingsItem>()
            .WithParameter(dispatch)
            .WithParameter(TypedParameter.From(_copyText));
        // Default presenter = MAUI modal page; hosts without MAUI pages (Linux web host) register their own afterwards.
        builder.RegisterType<MauiQrPresenter>().As<IMcpQrPresenter>().WithParameter(dispatch).SingleInstance();
        builder.RegisterSettingsItem<McpBufferSettingsItem>().WithParameter(dispatch);
        // The summary line of the collapsed group; the control switches (McpControlModule) are optional for it.
        builder.RegisterSettingsGroupSummary<McpGroupSummary>().WithParameter(dispatch);
    }
}
