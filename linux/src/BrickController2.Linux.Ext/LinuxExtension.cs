// LinuxExtension: the ILinuxHostExtension that brings the MCP server, the MQTT client and the git storage into the Linux host.
using System;
using System.Collections.Generic;
using Autofac;
using BrickController2.CreationManagement.Sync;
using BrickController2.GitStorage.DI;
using BrickController2.GitStorage.Security;
using BrickController2.GitStorage.Settings;
using BrickController2.Linux.Bluetooth;
using BrickController2.Linux.Ext.GitStorage;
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
using BrickController2.UI.Services.Navigation;
using Module = Autofac.Module;

namespace BrickController2.Linux.Ext;

/// <summary>
/// Registers the MCP, MQTT and git storage blocks in the mandatory order and replaces everything MAUI bound by Linux
/// implementations. MCP and MQTT are switched off by default and, like the git storage (repository and login), are
/// configured on the web settings page through the generic settings rows of the blocks.
/// </summary>
public sealed class LinuxExtension : ILinuxHostExtension
{
    /// <inheritdoc />
    public string Name => "MCP + MQTT + Git storage";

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

        // the git storage decorates nothing, so its place among the blocks does not matter
        yield return new GitStorageModule();

        // the seams come after ALL block modules: Autofac lets the last registration win. They do not decorate anything,
        // so the BLE decorator order above stays as required.
        yield return new LinuxSeamsModule(context);
    }

    /// <inheritdoc />
    public IReadOnlyList<string> StatusLines(IComponentContext services)
    {
        var mcp = services.Resolve<IMcpServerService>().Status;
        var mqtt = services.Resolve<IMqttClientService>().Status;
        var repository = services.Resolve<GitStorageSettings>().Repository;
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
            repository is null ? "Git storage: not connected" : $"Git storage: {repository}",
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
            // the git credentials: the same 0600 file, "stored without encryption" is shown on the Login row
            builder.RegisterType<GitFileSecretStore>().As<IGitSecretStore>().SingleInstance();
            builder.Register(_ => new LinuxGitStorageEnvironment(context.DataDirectory)).As<IGitStorageEnvironment>().SingleInstance();
            builder.Register(_ => new LinuxGitSignInPlatform(context.CopyText)).As<IGitSignInPlatform>().SingleInstance();
            // the "Repository browser" row opens the repository page of the web UI
            builder.RegisterType<LinuxNavigationService>().As<INavigationService>().SingleInstance();
            // create the sync service at start: it watches the creation lists and asks whether the repository file goes too when
            // a linked item is deleted, also when that happens through MCP before any page was opened
            builder.RegisterBuildCallback(container => container.Resolve<IItemSyncService>());

            builder.RegisterType<LinuxAppEnvironment>().As<IAppEnvironment>().SingleInstance();

            // EmbedIO logs every MCP request through Swan to the console (about one line per request, so tens per second
            // while a client drives motors); the journal gains nothing from it. Warnings and errors stay.
            // BC2_MCP_REQUEST_LOG=on keeps the request lines too.
            SwanConsoleFilter.InstallUnlessRequestLogOn(Environment.GetEnvironmentVariable(SwanConsoleFilter.RequestLogVariable));
            builder.RegisterType<LinuxUiUsageProbe>().As<IUiUsageProbe>().SingleInstance();
            builder.RegisterType<LinuxUiNavigator>().As<IUiNavigator>().SingleInstance();
            // connect_device names a full USB stick as the reason of a failed connect
            builder.RegisterType<LinuxConnectFailureExplainer>().As<IConnectFailureExplainer>().SingleInstance();
            builder.RegisterType<LinuxUiDispatcher>().As<IUiDispatcher>().SingleInstance();
            builder.RegisterType<LinuxMqttEnvironment>().As<IMqttEnvironment>().SingleInstance();
            // the QR code of the MCP access is a dialog of the web UI (the module registered a MAUI page presenter before)
            builder.Register(_ => new LinuxQrPresenter(context.ShowQr)).As<IMcpQrPresenter>().SingleInstance();

            // the read-only MCP tool advertising_shaper: it gets the shaper of the real Linux Bluetooth service, but only while the
            // shaper is switched on (BC2_ADVERTISING_SHAPER); simulated Bluetooth or the shaper off answers supported=false
            builder.Register(c => new BrickController2.McpServer.Control.Tools.AdvertisingShaperTool(
                    c.ResolveOptional<LinuxBluetoothLEService>() is { UseShaper: true } service ? service.Shaper : null))
                .As<BrickController2.McpServer.Protocol.IMcpTool>().SingleInstance();

            // the MCP request body: 64 KB for the apps, but this host takes the base64 image of usb_stick_flash (only from authorized clients,
            // the body of any other request is never read) and gives such a client more time to send it
            builder.RegisterInstance(new McpHttpLimits(UsbStickToolSet.MaxRequestBodyBytes, TimeSpan.FromSeconds(60))).AsSelf();

            // the MCP tools of the optional USB advertiser stick (usb_stick_*)
            builder.RegisterType<UsbStickToolSet>().AsSelf().SingleInstance();
            for (var index = 0; index < UsbStickToolSet.ToolCount; index++)
            {
                var position = index;
                builder.Register(c => c.Resolve<UsbStickToolSet>().All[position]).As<BrickController2.McpServer.Protocol.IMcpTool>().SingleInstance();
            }
        }
    }
}
