using System;
using Android.App;
using Android.Content;
using Android.Runtime;
using Microsoft.Maui;
using Microsoft.Maui.Controls.Hosting;
using Microsoft.Maui.Hosting;
using Autofac;
using Autofac.Extensions.DependencyInjection;
using BrickController2.Android.UI.CustomHandlers;
using BrickController2.BusinessLogic.DI;
using BrickController2.CreationManagement.DI;
using BrickController2.Database.DI;
using BrickController2.DeviceManagement.DI;
using BrickController2.InputDeviceManagement.DI;
using BrickController2.McpServer.DI;
using BrickController2.Mqtt.DI;
using BrickController2.Extensions;
using BrickController2.Droid.PlatformServices.DI;
using BrickController2.Droid.UI.Services.DI;
using BrickController2.UI.Controls;
using BrickController2.UI.DI;
using Microsoft.Extensions.Logging;
using ZXing.Net.Maui.Controls;

namespace BrickController2.Droid
{
    [Application]
    public class MainApplication : MauiApplication
    {
        public MainApplication(IntPtr handle, JniHandleOwnership transer)
            : base(handle, transer)
        {
        }

        public override void OnCreate()
        {
            base.OnCreate();
        }

        protected override MauiApp CreateMauiApp()
        {
            var builder = MauiApp.CreateBuilder();

            // Without this MAUI registers null loggers (MauiAppBuilder.ConfigureDefaultLogging only adds NullLoggerFactory
            // and NullLogger<T> when the logging was never touched), so ILogger<T> output would never reach the
            // ILoggerProvider registrations of the container (MCP trace, MQTT). Reading builder.Logging adds the real
            // logging services; information level and above is passed on.
            builder.Logging.SetMinimumLevel(LogLevel.Information);

            builder
                .UseMauiApp<App>()
                .ConfigureSymbolFonts()
                .ConfigureMauiHandlers(handlers =>
                {
                    handlers.AddHandler<ExtendedSlider, ExtendedSliderHandler>();
                })
                .UseBarcodeReader()
                .ConfigureContainer(new AutofacServiceProviderFactory(), autofacBuilder =>
                {
                    autofacBuilder.RegisterInstance(this).As<Context>();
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
                });

            return builder.Build();
        }
    }
}