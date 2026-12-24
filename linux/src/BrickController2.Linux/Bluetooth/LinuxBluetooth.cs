// LinuxBluetooth: registration of the real Bluetooth service (BlueZ); falls back to "unavailable" until M5 is wired.
using Autofac;
using BrickController2.PlatformServices.BluetoothLE;

namespace BrickController2.Linux.Bluetooth;

/// <summary>
/// Entry point for registering the Bluetooth backend of the host.
/// </summary>
public static class LinuxBluetooth
{
    /// <summary>
    /// Registers the Bluetooth service used when the host is not simulating.
    /// </summary>
    /// <param name="builder">Container builder.</param>
    public static void Register(ContainerBuilder builder)
        => builder.RegisterType<UnavailableBluetoothLEService>().As<IBluetoothLEService>().SingleInstance();
}
