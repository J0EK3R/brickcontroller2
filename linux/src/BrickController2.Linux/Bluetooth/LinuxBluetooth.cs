// LinuxBluetooth: registration of the real Bluetooth service (BlueZ client, advertising transport, scan/GATT service).
using System.Globalization;
using System.Linq;
using Autofac;
using BrickController2.Linux.BlueZ;
using BrickController2.Linux.Composition;
using BrickController2.Linux.UsbStick;
using BrickController2.PlatformServices.BluetoothLE;
using Microsoft.Extensions.Logging;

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
    {
        builder.Register(c => new BlueZClient(c.Resolve<LinuxHostOptions>().Adapter, null, c.Resolve<ILogger<BlueZClient>>())).As<IBlueZClient>().SingleInstance();
        builder.Register(c =>
        {
            var options = c.Resolve<LinuxHostOptions>();
            var client = c.Resolve<IBlueZClient>();
            var logger = c.Resolve<ILogger<LinuxBluetoothLEService>>();
            return new LinuxBluetoothLEService(
                client,
                options.Adapter,
                () => AdvertisingTransportSelector.SelectAsync(
                    options.Advertiser,
                    () => OpenManagementTransport(options.Adapter, logger),
                    async () => await client.HasAdvertisingManagerAsync() ? new BlueZAdvertisingTransport(client) : null,
                    logger),
                logger,
                options.AdvertisingShaper,
                options.AdvertisingSets,
                options.AdvertisingDwellMs,
                stick: c.ResolveOptional<IStickAdvertiserSelector>());
        }).AsSelf().As<IBluetoothLEService>().SingleInstance(); // also as itself: lifecycle service and diagnostics need the real service

        // the shaper diagnostics (MCP tool advertising_shaper) come from the undecorated service
        builder.Register(c => c.Resolve<LinuxBluetoothLEService>().AdvertisingShaperDiagnostics).As<IAdvertisingShaperDiagnostics>().SingleInstance();
    }

    /// <summary>
    /// Opens the management socket and reads the advertising features; null when that is not possible.
    /// </summary>
    internal static IAdvertisingTransport? OpenManagementTransport(string adapter, ILogger? logger = null)
    {
        var digits = new string(adapter.Where(char.IsDigit).ToArray());
        if (!ushort.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var controller))
        {
            return null;
        }

        // the channel stays open for the life of the process, the transport owns it from here on
        var channel = MgmtSocketChannel.TryOpen();
        if (channel is null)
        {
            return null;
        }

        var transport = MgmtAdvertisingTransport.TryCreate(channel, controller, logger: logger);
        if (transport is null)
        {
            channel.Dispose();
        }

        return transport;
    }
}
