// LinuxExtension: the ILinuxHostExtension that brings the MCP server and the MQTT client into the Linux host.
using System;
using System.Collections.Generic;
using Autofac;
using BrickController2.Linux.Ext.Mcp;
using BrickController2.Linux.Ext.Mqtt;
using BrickController2.Linux.Ext.Secrets;
using BrickController2.Linux.Ext.UsbStick;
using BrickController2.Linux.Extensions;
using BrickController2.McpServer.Access;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.DI;
using BrickController2.McpServer.Hosting;
using BrickController2.McpServer.Tools;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.DI;
using BrickController2.Mqtt.Settings;
using Module = Autofac.Module;

namespace BrickController2.Linux.Ext;

/// <summary>
/// Registers the MCP and MQTT blocks in the mandatory order and replaces everything MAUI bound by Linux
/// implementations. Both services are switched off by default and are configured on the web settings page through the
/// generic settings rows of the blocks.
/// </summary>
public sealed class LinuxExtension : ILinuxHostExtension
{
    /// <inheritdoc />
    public string Name => "MCP + MQTT";

    /// <inheritdoc />
    public IEnumerable<Module> CreateModules(LinuxExtensionContext context)
    {
        // MCP first: McpServerModule must be the last module that decorates IBluetoothLEService and McpControlModule
        // must follow it directly, so the gate wraps the traffic capture (see the module documentation).
        yield return new McpServerModule(context.Dispatch, context.CopyText);
        yield return new McpOutputsModule();
        yield return new McpControlModule(context.Dispatch);

        yield return new MqttModule(context.Dispatch);
        yield return new MqttValuesModule(context.Dispatch);
        yield return new MqttControlModule(context.Dispatch);

        // the seams come after ALL block modules: Autofac lets the last registration win. They do not decorate anything,
        // so the BLE decorator order above stays as required.
        yield return new LinuxSeamsModule(context);
    }

    /// <inheritdoc />
    public IReadOnlyList<string> StatusLines(IComponentContext services)
    {
        var mcp = services.Resolve<IMcpServerService>().Status;
        var mqtt = services.Resolve<IMqttClientService>().Status;
        return
        [
            mcp.State switch
            {
                McpServerState.Running => $"MCP: listening on {mcp.Url}",
                McpServerState.Error => $"MCP: error ({mcp.Error})",
                _ => $"MCP: {mcp.State.ToString().ToLowerInvariant()}",
            },
            // the stopped state has no text of its own
            mqtt.State == MqttState.Stopped ? "MQTT: switched off" : $"MQTT: {mqtt.Text.ToLowerInvariant()}",
        ];
    }

    /// <summary>
    /// Replaces the MAUI bound services of both blocks by their Linux counterparts.
    /// </summary>
    private sealed class LinuxSeamsModule(LinuxExtensionContext context) : Module
    {
        /// <inheritdoc />
        protected override void Load(ContainerBuilder builder)
        {
            // one file for both secrets; each block has its own ISecretStore interface, so the overrides do not clash
            builder.RegisterInstance(new SecretFile(context.DataDirectory)).AsSelf();
            builder.RegisterType<McpFileSecretStore>().As<BrickController2.McpServer.Security.ISecretStore>().SingleInstance();
            builder.RegisterType<MqttFileSecretStore>().As<BrickController2.Mqtt.Settings.ISecretStore>().SingleInstance();

            builder.RegisterType<LinuxAppEnvironment>().As<IAppEnvironment>().SingleInstance();
            builder.RegisterType<LinuxUiUsageProbe>().As<IUiUsageProbe>().SingleInstance();
            builder.RegisterType<LinuxUiNavigator>().As<IUiNavigator>().SingleInstance();
            builder.RegisterType<LinuxUiDispatcher>().As<IUiDispatcher>().SingleInstance();
            builder.RegisterType<LinuxMqttEnvironment>().As<IMqttEnvironment>().SingleInstance();
            // the QR code of the MCP access is a dialog of the web UI (the module registered a MAUI page presenter before)
            builder.Register(_ => new LinuxQrPresenter(context.ShowQr)).As<IMcpQrPresenter>().SingleInstance();

            // the MCP tools of the optional USB advertiser stick (usb_stick_*)
            builder.RegisterType<UsbStickToolSet>().AsSelf().SingleInstance();
            for (var index = 0; index < UsbStickToolSet.ToolCount; index++)
            {
                var position = index;
                builder.Register(c => c.Resolve<UsbStickToolSet>().All[position]).As<BrickController2.McpServer.Protocol.IMcpTool>().SingleInstance();
            }

            // EmbedIO logs every MCP request through Swan to the console (about one line per request, so tens per second
            // while a client drives motors); the journal gains nothing from it. Warnings and errors stay.
            // BC2_MCP_REQUEST_LOG=on keeps the request lines too.
            if (!string.Equals(Environment.GetEnvironmentVariable("BC2_MCP_REQUEST_LOG"), "on", StringComparison.OrdinalIgnoreCase))
            {
                SwanConsoleFilter.Install();
            }

            // thread pool / timer measurements for the advertising_shaper tool; started as soon as the container is built
            builder.RegisterType<RuntimeLoadMonitor>().As<BrickController2.McpServer.Diagnostics.IRuntimeLoadDiagnostics>().AsSelf().SingleInstance().AutoActivate();
        }
    }
}
