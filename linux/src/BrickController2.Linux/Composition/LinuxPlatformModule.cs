// LinuxPlatformModule: Autofac module with everything the core expects from a platform project.
using Autofac;
using BrickController2.DeviceManagement.CaDA;
using BrickController2.DeviceManagement.JieStar;
using BrickController2.DeviceManagement.MouldKing;
using BrickController2.DeviceManagement.PowerBox;
using BrickController2.Droid.PlatformServices.DeviceManagement.CaDA;
using BrickController2.Droid.PlatformServices.DeviceManagement.JieStar;
using BrickController2.Droid.PlatformServices.DeviceManagement.MouldKing;
using BrickController2.Droid.PlatformServices.DeviceManagement.PowerBox;
using BrickController2.Linux.Platform;
using BrickController2.Linux.Simulation;
using BrickController2.Linux.UsbStick;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.PlatformServices.Localization;
using BrickController2.PlatformServices.Infrared;
using BrickController2.UI.Services.AppIdentifier;
using BrickController2.UI.Services.Background;
using BrickController2.UI.Services.MainThread;
using BrickController2.UI.Services.Preferences;
using BrickController2.UI.Services.Translation;
using System.IO;

namespace BrickController2.Linux.Composition;

/// <summary>
/// Registers the platform services of the Linux host (the equivalent of the Android <c>PlatformServicesModule</c>).
/// </summary>
public sealed class LinuxPlatformModule : Module
{
    private readonly LinuxHostOptions _options;
    private readonly System.Action<ContainerBuilder>? _bluetoothRegistration;

    /// <summary>
    /// Creates the module.
    /// </summary>
    /// <param name="options">Host options (data folder, simulation flag).</param>
    /// <param name="bluetoothRegistration">
    /// Registers the real Bluetooth service; used when <see cref="LinuxHostOptions.Simulate"/> is false.
    /// </param>
    public LinuxPlatformModule(LinuxHostOptions options, System.Action<ContainerBuilder>? bluetoothRegistration = null)
    {
        _options = options;
        _bluetoothRegistration = bluetoothRegistration;
    }

    /// <inheritdoc />
    protected override void Load(ContainerBuilder builder)
    {
        builder.RegisterInstance(_options);

        // the core uses the MAUI MainThread; this host has none, so the ordered dispatcher becomes it (see OrderedDispatcher)
        OrderedDispatcher.Install();
        builder.RegisterType<NullInfraredService>().As<IInfraredService>().SingleInstance();
        builder.RegisterType<HostMainThreadService>().As<IMainThreadService>().SingleInstance();
        builder.RegisterType<HostBackgroundService>().As<IBackgroundService>().SingleInstance();
        // pages of the browser sessions report the creations and sequences they have open (read by the MCP usage probe)
        builder.RegisterType<OpenPageRegistry>().AsSelf().SingleInstance();
        builder.RegisterType<HostLocalizationService>().As<ILocalizationService>().SingleInstance();
        builder.RegisterType<HostTranslationService>().As<ITranslationService>().SingleInstance();

        // preferences live in the data folder; the AppIdentifierService of the core only needs them
        builder.Register(_ => new JsonPreferencesService(Path.Combine(_options.DataDirectory, "preferences.json")))
            .As<IPreferencesService>().SingleInstance();
        builder.RegisterType<AppIdentifierService>().As<IAppIdentifierService>().SingleInstance();

        // advertising crypto: the Android implementations are pure C# and produce the payload layout we need
        builder.RegisterType<MKPlatformService>().As<IMKPlatformService>().SingleInstance();
        builder.RegisterType<CaDAPlatformService>().As<ICaDAPlatformService>().SingleInstance();
        builder.RegisterType<JieStarPlatformService>().As<IJieStarPlatformService>().SingleInstance();
        builder.RegisterType<PowerBoxPlatformService>().As<IPowerBoxPlatformService>().SingleInstance();

        // the USB advertiser stick (mode Off by default: nothing is opened until it is switched on)
        builder.RegisterModule(new UsbStickModule());

        if (_options.Simulate)
        {
            builder.RegisterType<SimulatedBluetoothLEService>().As<IBluetoothLEService>().AsSelf().SingleInstance();
        }
        else
        {
            _bluetoothRegistration?.Invoke(builder);
        }
    }
}
