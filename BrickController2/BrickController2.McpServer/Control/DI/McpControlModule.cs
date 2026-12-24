// Autofac registrations of the MCP control features (stage 2).
using System;
using Autofac;
using BrickController2.Extensions;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Sequences;
using BrickController2.McpServer.Control.Ble;
using BrickController2.McpServer.Control.Settings;
using BrickController2.McpServer.Control.Tools;
using BrickController2.McpServer.Creations;
using BrickController2.McpServer.Creations.Tools;
using BrickController2.McpServer.Protocol;
using BrickController2.McpServer.Tools;
using BrickController2.PlatformServices.BluetoothLE;
using Microsoft.Maui.ApplicationModel;

namespace BrickController2.McpServer.DI;

/// <summary>
/// Registers device control and raw send. The platform heads register it after <see cref="McpServerModule"/>: Autofac
/// applies decorators in registration order, so the <see cref="GatedBluetoothLEService"/> is the outermost BLE decorator.
/// It wraps the traffic capture, therefore the capture still records every write (including raw telegrams), and the
/// gate itself does not change what is captured. Nothing here references a device type, so the module compiles and
/// runs in every channel; the raw profile is chosen by <c>DeviceType.ToString()</c> at runtime.
/// </summary>
public sealed class McpControlModule : Module
{
    private readonly Action<Action> _dispatch;

    /// <summary>
    /// Creates the module with the MAUI behaviour (the platform heads use this constructor; the generic
    /// <c>RegisterModule&lt;T&gt;()</c> needs it).
    /// </summary>
    public McpControlModule() : this(null)
    {
    }

    /// <summary>
    /// Creates the module. The optional hook is for hosts without MAUI Essentials; the platform heads pass nothing.
    /// </summary>
    /// <param name="dispatch">Runs an action on the UI thread (default: <c>MainThread.BeginInvokeOnMainThread</c>).</param>
    public McpControlModule(Action<Action>? dispatch)
    {
        _dispatch = dispatch ?? MainThread.BeginInvokeOnMainThread;
    }

    /// <inheritdoc />
    protected override void Load(ContainerBuilder builder)
    {
        RegisterCore(builder);
        RegisterTools(builder);
        RegisterSettings(builder);
    }

    /// <summary>
    /// Leases, registry, session, BLE decorator and the UI seams.
    /// </summary>
    private static void RegisterCore(ContainerBuilder builder)
    {
        builder.RegisterInstance(TimeProvider.System).As<TimeProvider>().SingleInstance().IfNotRegistered(typeof(TimeProvider));
        builder.RegisterType<ControlAudit>().AsSelf().SingleInstance();
        builder.RegisterType<ConnectionRegistry>().AsSelf().SingleInstance();
        builder.RegisterType<OutputLeaseManager>().AsSelf().SingleInstance();
        builder.RegisterType<RawSender>().AsSelf().SingleInstance();
        builder.RegisterType<RawAdvertiser>().AsSelf().SingleInstance();
        builder.RegisterType<CalibrationGuard>().AsSelf().SingleInstance();
        builder.RegisterType<DeviceStateGuard>().AsSelf().SingleInstance();
        builder.RegisterType<DeviceManagementGate>().AsSelf().SingleInstance();
        builder.RegisterType<ManualDeviceCatalog>().AsSelf().SingleInstance();
        builder.RegisterType<ControlGate>().AsSelf().SingleInstance();
        builder.RegisterType<DeviceManagerRawProfileLookup>().As<IRawProfileLookup>().SingleInstance();
        builder.RegisterType<MauiUiUsageProbe>().As<IUiUsageProbe>().SingleInstance();
        builder.RegisterType<MauiUiNavigator>().As<IUiNavigator>().SingleInstance();
        builder.Register(c => new MarshalingUiDispatcher(MainThread.InvokeOnMainThreadAsync, c.Resolve<TimeProvider>())).As<IUiDispatcher>().SingleInstance();
        builder.RegisterType<McpControlSettings>().As<IMcpControlSettings>().SingleInstance();

        // IStartable: the session subscribes to the stop triggers when the container is built.
        builder.RegisterType<ControlSession>().AsSelf().As<IStartable>().SingleInstance();

        builder.RegisterDecorator<GatedBluetoothLEService, IBluetoothLEService>();
    }

    /// <summary>
    /// The new tools and the decorators of four stage 1 tools (selected by implementation type, so they apply to
    /// the inner tool and to other decorators of the same tool alike).
    /// </summary>
    private static void RegisterTools(ContainerBuilder builder)
    {
        builder.RegisterType<ConnectDeviceTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<DisconnectDeviceTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<SetOutputTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<SendRawTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<AdvertiseRawTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<SetDeviceSettingsTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<CalibrateOutputTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<GetUiStateTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<NavigateTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<ScanDevicesTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<RenameDeviceTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<DeleteDeviceTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<ListManualDevicesTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<AddManualDevicesTool>().As<IMcpTool>().SingleInstance();

        RegisterCreationTools(builder);

        // the platform registers IAdvertisingShaperDiagnostics (Android, Linux); elsewhere the tool answers 'not supported'
        builder.RegisterType<AdvertisingShaperTool>().As<IMcpTool>().SingleInstance();

        builder.RegisterDecorator<ControlAppInfoToolDecorator, IMcpTool>(ctx => ctx.ImplementationType == typeof(AppInfoTool));
        builder.RegisterDecorator<ControlStopAllToolDecorator, IMcpTool>(ctx => ctx.ImplementationType == typeof(StopAllTool));
        builder.RegisterDecorator<ControlOutputsToolDecorator, IMcpTool>(ctx => ctx.ImplementationType == typeof(GetOutputsTool));
        builder.RegisterDecorator<ControlGetDeviceToolDecorator, IMcpTool>(ctx => ctx.ImplementationType == typeof(GetDeviceTool));
    }

    /// <summary>
    /// The tools that manage creations and sequences and the services behind them.
    /// </summary>
    private static void RegisterCreationTools(ContainerBuilder builder)
    {
        builder.RegisterType<SequenceRunner>().AsSelf().SingleInstance();
        builder.RegisterType<CreationGateway>().AsSelf().SingleInstance();
        builder.RegisterType<CreationValidator>().AsSelf().SingleInstance();
        builder.RegisterType<ImportEngine>().AsSelf().SingleInstance();

        builder.RegisterType<ListCreationsTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<ExportCreationsTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<ImportCreationsTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<RenameCreationTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<DeleteCreationTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<ValidateCreationTool>().As<IMcpTool>().SingleInstance();

        builder.RegisterType<ListSequencesTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<GetSequenceTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<ExportSequencesTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<ImportSequencesTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<CreateSequenceTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<UpdateSequenceTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<DuplicateSequenceTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<DeleteSequenceTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<StartSequenceTool>().As<IMcpTool>().SingleInstance();
        builder.RegisterType<StopSequenceTool>().As<IMcpTool>().SingleInstance();
    }

    /// <summary>
    /// The two switches on the settings page (orders 240 and 250 in the MCP group).
    /// </summary>
    private void RegisterSettings(ContainerBuilder builder)
    {
        var dispatch = TypedParameter.From(_dispatch);
        builder.RegisterSettingsItem<McpAllowControlSettingsItem>().WithParameter(dispatch);
        builder.RegisterSettingsItem<McpAllowRawSettingsItem>().WithParameter(dispatch);
    }
}
