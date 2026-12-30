using Autofac;
using Autofac.Extensions.DependencyInjection;
using BrickController2.BusinessLogic.DI;
using BrickController2.CreationManagement.DI;
using BrickController2.Database.DI;
using BrickController2.DeviceManagement.DI;
using BrickController2.Extensions;
using BrickController2.GitStorage.DI;
using BrickController2.InputDeviceManagement.DI;
using BrickController2.McpServer.DI;
using BrickController2.Mqtt.DI;
using BrickController2.UI.Controls;
using BrickController2.UI.DI;
using BrickController2.Windows.PlatformServices.DI;
using BrickController2.Windows.UI.CustomHandlers;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Controls.Hosting;
using Microsoft.Maui.Hosting;
using Windows.Devices.Input;
using ZXing.Net.Maui.Controls;

namespace BrickController2.Windows;

/// <summary>
/// Provides application-specific behavior to supplement the default Application class.
/// </summary>
public partial class App : MauiWinUIApplication
{
    public App()
    {
        InitializeComponent();
    }
    protected override MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder
            .UseMauiApp<BrickController2.App>()
            .ConfigureSymbolFonts()
            .ConfigureLogging()
            .ConfigureMauiHandlers(handlers =>
            {
                BrickController2.Windows.PlatformServices.CameraView.CameraSurfaceFocus.Apply(); // camera view block

                handlers
                    .AddHandler<ExtendedSlider, ExtendedSliderHandler>()
                ;

                // handle swipe if there is no touch screen
                var capablitities = new TouchCapabilities();
                if (capablitities.TouchPresent == 0)
                {
                    handlers.AddHandler<SwipeView, CustomSwipeViewHandler>();
                }
            })
            .UseBarcodeReader()
            .ConfigureContainer(new AutofacServiceProviderFactory(), autofacBuilder =>
            {
                autofacBuilder.RegisterModule<PlatformServicesModule>();
                autofacBuilder.RegisterModule<UsbStickModule>();
                autofacBuilder.RegisterModule<BusinessLogicModule>();
                autofacBuilder.RegisterModule<DatabaseModule>();
                autofacBuilder.RegisterModule<CreationManagementModule>();
                autofacBuilder.RegisterModule<DeviceManagementModule>();
                autofacBuilder.RegisterModule<InputDeviceManagementModule>();
                autofacBuilder.RegisterModule<UiModule>();
                // MQTT client (bolt-on, off by default); keep it registered after all core modules.
                autofacBuilder.RegisterModule<MqttModule>();
                autofacBuilder.RegisterModule<MqttValuesModule>();
                autofacBuilder.RegisterModule<MqttControlModule>();
                // MCP diagnostics server: must stay the last module that decorates IBluetoothLEService (its capture decorator has to wrap all other BLE decorators).
                autofacBuilder.RegisterModule<McpServerModule>();
                autofacBuilder.RegisterModule<McpOutputsModule>(); // MCP outputs extension: adds no BLE decorator
                // MCP device control and raw send: after the server module so its BLE decorator is the outermost one.
                autofacBuilder.RegisterModule<McpControlModule>();
                autofacBuilder.RegisterModule<GitStorageModule>();
            });

        return builder.Build();
    }
}
