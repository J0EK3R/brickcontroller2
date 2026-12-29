// WebServicesModule: Autofac registrations of the web layer, added to the host composition as an extra module.
using Autofac;
using BrickController2.Extensions;
using BrickController2.CreationManagement;
using BrickController2.CreationManagement.Sharing;
using BrickController2.CreationManagement.Sync;
using BrickController2.UI.Services.Dialog;

namespace BrickController2.Web.Services;

/// <summary>
/// Registers the singletons of the web layer. They are registered in Autofac (not in the ASP.NET collection) because
/// they depend on core services and need <c>Func&lt;IPlayLogic&gt;</c>.
/// </summary>
public sealed class WebServicesModule : Module
{
    private readonly HostInfo _hostInfo;
    private readonly LogBuffer _logBuffer;
    private readonly IWebAccess _access;
    private readonly IUiLanguageSetting _language;

    /// <summary>
    /// Creates the module.
    /// </summary>
    /// <param name="hostInfo">Facts about the host.</param>
    /// <param name="logBuffer">Log buffer shared with the logger provider.</param>
    /// <param name="access">Login state of the web UI.</param>
    /// <param name="language">Configured UI language; the default setting (browser language) when omitted.</param>
    public WebServicesModule(HostInfo hostInfo, LogBuffer logBuffer, IWebAccess access, IUiLanguageSetting? language = null)
    {
        _language = language ?? new UiLanguageSetting();
        _access = access;
        _hostInfo = hostInfo;
        _logBuffer = logBuffer;
    }

    /// <inheritdoc />
    protected override void Load(ContainerBuilder builder)
    {
        builder.RegisterInstance(_hostInfo);
        builder.RegisterInstance(_access);
        builder.RegisterInstance(_language);
        builder.RegisterInstance(_logBuffer);
        builder.RegisterInstance(new PlayOptions());
        builder.Register(_ => new CircuitRegistry()).AsSelf().As<ICircuitRegistry>().SingleInstance();
        builder.RegisterType<DeviceImages>().AsSelf().SingleInstance();
        builder.RegisterType<ManualDeviceService>().AsSelf().SingleInstance();
        builder.RegisterType<ScanService>().AsSelf().SingleInstance();
        builder.RegisterType<ManualConnectionService>().AsSelf().SingleInstance();
        builder.RegisterType<PlaySession>().AsSelf().SingleInstance();
        builder.RegisterType<InputMonitor>().AsSelf().SingleInstance();
        // the JSON side of the core sharing managers (their clipboard methods are never called on this host)
        builder.RegisterType<SharingManager<Creation>>().As<ISharingManager<Creation>>().SingleInstance();
        builder.RegisterType<SharingManager<ControllerProfile>>().As<ISharingManager<ControllerProfile>>().SingleInstance();
        builder.RegisterType<SharingManager<Sequence>>().As<ISharingManager<Sequence>>().SingleInstance();
        builder.RegisterType<SharingService>().AsSelf().SingleInstance();
        builder.RegisterType<HelpPages>().AsSelf().SingleInstance();
        // the optional external store of creations and sequences: inactive here, a module (git storage) registers the real one later
        builder.RegisterType<NullItemSyncService>().As<IItemSyncService>().SingleInstance().PreserveExistingDefaults();
        // per circuit / request: the culture is read when a text is looked up
        builder.RegisterType<CoreText>().AsSelf().InstancePerLifetimeScope();

        // the row of the USB advertiser stick on the settings page (an instance per page, like the core rows)
        builder.RegisterSettingsItem<UsbStickSettingsItem>();

        // the core dialog service forwards to the dialog server that the layout of the newest browser tab registers
        builder.RegisterType<DialogService>().As<IDialogService>().As<IDialogServerHost>().SingleInstance();
    }
}
