// UsbStickModule: Autofac registrations of the USB advertiser stick support of the Linux host.
using System;
using Autofac;
using BrickController2.Linux.Composition;
using BrickController2.PlatformServices.BluetoothLE.UsbStick;
using BrickController2.UI.Services.Preferences;
using Microsoft.Extensions.Logging;

namespace BrickController2.Linux.UsbStick;

/// <summary>
/// Registers the stick service, its locator, the selector the Bluetooth service asks and the flasher. Registering costs nothing: no port is
/// opened and no task runs until the setting <c>UsbAdvertiser</c> is not Off (or an MCP tool asks for the stick).
/// </summary>
public sealed class UsbStickModule : Module
{
    /// <inheritdoc />
    protected override void Load(ContainerBuilder builder)
    {
        // the locator reads the chosen stick from the preferences on every call, so a change applies without a new locator
        builder.Register(c =>
        {
            var preferences = c.Resolve<IPreferencesService>();
            // the roots can be redirected to a prepared tree (BC2_STICK_SYSFS_ROOT / BC2_STICK_DEV_ROOT): the UI smoke test of the firmware
            // panel uses it to show sticks without hardware; on a real host both are unset
            return new LinuxStickLocator(
                Environment.GetEnvironmentVariable("BC2_STICK_SYSFS_ROOT") ?? "/sys/class/tty",
                Environment.GetEnvironmentVariable("BC2_STICK_DEV_ROOT") ?? "/dev",
                () => LinuxStickService.ReadPreferredId(preferences));
        }).As<IStickLocator>().As<IStickDirectory>().AsSelf().SingleInstance();
        // explicit factory: the optional constructor parameters (clock, delay) must stay at their defaults
        builder.Register(c => new LinuxStickService(c.Resolve<IStickLocator>(), c.Resolve<IPreferencesService>(), c.Resolve<ILoggerFactory>())).AsSelf().SingleInstance();
        builder.RegisterType<StickAdvertiserSelector>().As<IStickAdvertiserSelector>().SingleInstance();
        builder.RegisterType<StickFirmwareFeatures>().AsSelf().SingleInstance();
        builder.Register(_ => new StickFirmwareCatalog()).AsSelf().SingleInstance();
        builder.Register(c => new StickFlasher(c.Resolve<LinuxStickService>(), c.Resolve<StickFirmwareCatalog>(), c.Resolve<LinuxHostOptions>().DataDirectory, c.Resolve<ILoggerFactory>()))
            .AsSelf().SingleInstance();
    }
}
