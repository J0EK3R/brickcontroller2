// WebServicesModule: Autofac registrations of the web layer, added to the host composition as an extra module.
using Autofac;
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

    /// <summary>
    /// Creates the module.
    /// </summary>
    /// <param name="hostInfo">Facts about the host.</param>
    /// <param name="logBuffer">Log buffer shared with the logger provider.</param>
    public WebServicesModule(HostInfo hostInfo, LogBuffer logBuffer)
    {
        _hostInfo = hostInfo;
        _logBuffer = logBuffer;
    }

    /// <inheritdoc />
    protected override void Load(ContainerBuilder builder)
    {
        builder.RegisterInstance(_hostInfo);
        builder.RegisterInstance(_logBuffer);
        builder.RegisterInstance(new PlayOptions());
        builder.Register(_ => new CircuitRegistry()).AsSelf().As<ICircuitRegistry>().SingleInstance();
        builder.RegisterType<DeviceImages>().AsSelf().SingleInstance();
        builder.RegisterType<ManualDeviceService>().AsSelf().SingleInstance();
        builder.RegisterType<ScanService>().AsSelf().SingleInstance();
        builder.RegisterType<ManualConnectionService>().AsSelf().SingleInstance();
        builder.RegisterType<PlaySession>().AsSelf().SingleInstance();

        // the core dialog service forwards to the dialog server that the layout of the newest browser tab registers
        builder.RegisterType<DialogService>().As<IDialogService>().As<IDialogServerHost>().SingleInstance();
    }
}
