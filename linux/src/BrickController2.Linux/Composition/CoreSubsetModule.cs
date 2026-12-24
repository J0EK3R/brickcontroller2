// CoreSubsetModule: the parts of CreationManagementModule / InputDeviceManagementModule that work without MAUI.
using Autofac;
using BrickController2.CreationManagement;
using BrickController2.InputDeviceManagement;
using BrickController2.Linux.Input;
using BrickController2.PlatformServices.InputDeviceService;

namespace BrickController2.Linux.Composition;

/// <summary>
/// Registers the creation repository/manager and the input device manager. Not registered on purpose:
/// the sharing managers (use the MAUI clipboard) and the sensor based input device (MAUI sensors).
/// </summary>
public sealed class CoreSubsetModule : Module
{
    /// <inheritdoc />
    protected override void Load(ContainerBuilder builder)
    {
        builder.RegisterType<CreationRepository>().As<ICreationRepository>().SingleInstance();
        builder.RegisterType<CreationManager>().As<ICreationManager>().SingleInstance();

        builder.RegisterType<InputDeviceManagerService>()
            .As<IInputDeviceManagerService>()
            .As<IInputDeviceEventServiceInternal>()
            .As<IInputDeviceEventService>()
            .SingleInstance();

        // browser sessions as controllers; IStartable makes Autofac create the service (and register it) at container build
        builder.RegisterType<WebInputDeviceService>()
            .AsSelf()
            .As<IInputDeviceService>()
            .As<IStartable>()
            .SingleInstance();
    }
}
