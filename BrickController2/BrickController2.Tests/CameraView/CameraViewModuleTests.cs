// Smoke test of the camera view block: its Autofac module must load into a container.
using Autofac;
using BrickController2.CameraView.DI;
using BrickController2.CameraView.Streaming;
using BrickController2.CameraView.UI;
using Microsoft.Maui.Controls;
using Moq;
using BrickController2.CameraView.Settings;
using BrickController2.UI.Services.Background;
using BrickController2.UI.Services.Preferences;
using BrickController2.UI.Services.Translation;
using System;
using Xunit;

namespace BrickController2.Tests.CameraView;

/// <summary>
/// Tests for <see cref="CameraViewModule"/>.
/// </summary>
public class CameraViewModuleTests
{
    /// <summary>
    /// The module can be registered and the container builds.
    /// </summary>
    [Fact]
    public void Module_LoadsIntoContainer()
    {
        var builder = new ContainerBuilder();
        builder.RegisterModule<CameraViewModule>();

        using var container = builder.Build();

        Assert.NotNull(container);
    }

    /// <summary>
    /// Without a platform factory the GraphicsView surface is the default.
    /// </summary>
    [Fact]
    public void SurfaceFactory_DefaultsToGraphicsView()
    {
        var builder = new ContainerBuilder();
        builder.RegisterModule<CameraViewModule>();

        using var container = builder.Build();

        Assert.IsType<GraphicsCameraSurfaceFactory>(container.Resolve<ICameraSurfaceFactory>());
    }

    /// <summary>
    /// A factory registered by the platform before the module keeps priority.
    /// </summary>
    [Fact]
    public void SurfaceFactory_PlatformRegistrationWins()
    {
        var builder = new ContainerBuilder();
        builder.RegisterType<PlatformFactory>().As<ICameraSurfaceFactory>();
        builder.RegisterModule<CameraViewModule>();

        using var container = builder.Build();

        Assert.IsType<PlatformFactory>(container.Resolve<ICameraSurfaceFactory>());
    }

    /// <summary>
    /// With its few outside dependencies the services of the panel resolve, and the hub and the store are shared.
    /// </summary>
    [Fact]
    public void PanelServices_ResolveAsSingletons()
    {
        var builder = new ContainerBuilder();
        builder.RegisterInstance(Mock.Of<IBackgroundService>());
        builder.RegisterInstance(Mock.Of<ITranslationService>());
        builder.RegisterInstance(Mock.Of<IPreferencesService>());
        builder.RegisterInstance(Mock.Of<IFrameDecoder>());
        builder.RegisterModule<CameraViewModule>();

        using var container = builder.Build();
        var services = container.Resolve<CameraPanelServices>();

        Assert.Same(services, container.Resolve<CameraPanelServices>());
        Assert.Same(services.Hub, container.Resolve<CameraStreamHub>());
        Assert.Same(services.Store, container.Resolve<ICameraSettingsStore>());
    }

    private sealed class PlatformFactory : ICameraSurfaceFactory
    {
        public View Create(StreamPlayer player, CameraOverlayTexts texts) => throw new NotSupportedException();
    }
}
