// Autofac module of the camera view feature block (live MJPEG streams shown in the app).
// It is registered with a single line in UiModule; all registrations of the block live here.
using Autofac;
using BrickController2.CameraView.Settings;
using BrickController2.CameraView.Streaming;
using BrickController2.CameraView.UI;
using BrickController2.Extensions;
using BrickController2.UI.Services.Background;
using BrickController2.UI.Services.Translation;

namespace BrickController2.CameraView.DI;

/// <summary>
/// Registers the services, pages and settings rows of the camera view block.
/// </summary>
public class CameraViewModule : Module
{
    /// <inheritdoc />
    protected override void Load(ContainerBuilder builder)
    {
        // Default drawing surface; a platform that registered its own factory earlier keeps it.
        builder.RegisterType<GraphicsCameraSurfaceFactory>().As<ICameraSurfaceFactory>().SingleInstance().PreserveExistingDefaults();

        builder.RegisterType<CameraSettingsStore>().As<ICameraSettingsStore>().SingleInstance();
        builder.RegisterType<CameraStreamFactory>().As<ICameraStreamFactory>().SingleInstance();
        builder.Register(c => new CameraStreamHub(c.Resolve<ICameraStreamFactory>(), c.Resolve<IBackgroundService>())).AsSelf().SingleInstance();
        builder.Register(_ => new Go2RtcImporter()).AsSelf().InstancePerDependency();
        builder.RegisterType<CameraConnectionTester>().AsSelf().InstancePerDependency();
        builder.Register(c => new CameraPanelServices(
            c.Resolve<ICameraSettingsStore>(),
            c.Resolve<CameraStreamHub>(),
            c.Resolve<ICameraSurfaceFactory>(),
            c.Resolve<ITranslationService>())).AsSelf().SingleInstance();

        builder.RegisterType<CameraPanelSwitch>().AsSelf().SingleInstance();
        builder.RegisterSettingsItem<CameraPanelSettingsItem>();
        builder.RegisterSettingsItem<CameraListSettingsItem>();
        // The summary line below the header of the collapsed group.
        builder.RegisterSettingsGroupSummary<CameraGroupSummary>();
    }
}
