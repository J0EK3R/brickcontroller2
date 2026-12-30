using Microsoft.Maui;
using Microsoft.Maui.Hosting;
using Microsoft.Maui.Controls.Hosting;
using Autofac;
using Autofac.Extensions.DependencyInjection;
using Foundation;
using BrickController2.BusinessLogic.DI;
using BrickController2.CreationManagement.DI;
using BrickController2.Database.DI;
using BrickController2.Extensions;
using BrickController2.DeviceManagement.DI;
using BrickController2.iOS.PlatformServices.DI;
using BrickController2.InputDeviceManagement.DI;
using BrickController2.McpServer.DI;
using BrickController2.Mqtt.DI;
using BrickController2.iOS.UI.Services.DI;
using BrickController2.GitStorage.DI;
using BrickController2.UI.DI;
using BrickController2.iOS.UI.CustomHandlers;
using BrickController2.UI.Controls;
using ZXing.Net.Maui.Controls;

namespace BrickController2.iOS
{
    [Register("AppDelegate")]
    public partial class AppDelegate : MauiUIApplicationDelegate
    {
        protected override MauiApp CreateMauiApp()
        {
            var builder = MauiApp.CreateBuilder();

            builder
                .UseMauiApp<App>()
                .ConfigureSymbolFonts()
                .ConfigureLogging()
                .ConfigureMauiHandlers(handlers =>
                {
                    handlers.AddHandler<ExtendedSlider, ExtendedSliderHandler>();
                })
                .UseBarcodeReader()
                .ConfigureContainer(new AutofacServiceProviderFactory(), autofacBuilder =>
                {
                    autofacBuilder.RegisterModule(new PlatformServicesModule());
                    autofacBuilder.RegisterModule(new UIServicesModule());

                    autofacBuilder.RegisterModule(new BusinessLogicModule());
                    autofacBuilder.RegisterModule(new DatabaseModule());
                    autofacBuilder.RegisterModule(new CreationManagementModule());
                    autofacBuilder.RegisterModule(new DeviceManagementModule());
                    autofacBuilder.RegisterModule(new InputDeviceManagementModule());
                    autofacBuilder.RegisterModule(new UiModule());
                    // MQTT client (bolt-on, off by default); keep it registered after all core modules.
                    autofacBuilder.RegisterModule(new MqttModule());
                    autofacBuilder.RegisterModule(new MqttValuesModule());
                    autofacBuilder.RegisterModule(new MqttControlModule());
                    // MCP diagnostics server: must stay the last module that decorates IBluetoothLEService (its capture decorator has to wrap all other BLE decorators).
                    autofacBuilder.RegisterModule(new McpServerModule());
                    autofacBuilder.RegisterModule(new McpOutputsModule()); // MCP outputs extension: adds no BLE decorator
                    // MCP device control and raw send: after the server module so its BLE decorator is the outermost one.
                    autofacBuilder.RegisterModule(new McpControlModule());
                    autofacBuilder.RegisterModule(new GitStorageModule());
                });

            return builder.Build();
        }
    }
}
