using System.Collections.Generic;
using System.Linq;
using Autofac;
using Autofac.Extensions.DependencyInjection;
using BrickController2.DeviceManagement;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.DI;
using BrickController2.Mqtt.Publishing;
using BrickController2.Mqtt.Settings;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Preferences;
using BrickController2.UI.Services.Settings;
using BrickController2.UI.Services.Translation;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace BrickController2.Tests.Mqtt;

/// <summary>
/// Wiring of <see cref="MqttModule"/> in a real Autofac container with mocked app services.
/// </summary>
public class MqttModuleTests
{
    private static IContainer BuildContainer(MemoryPreferences? preferences = null, MqttModule? module = null, bool realLoggerFactory = false)
    {
        var builder = new ContainerBuilder();
        if (realLoggerFactory)
        {
            // The same wiring as the app: MAUI puts AddLogging into the service collection, Autofac merges it with its registrations.
            builder.Populate(new ServiceCollection().AddLogging());
        }

        var devices = new Mock<IDeviceManager>();
        devices.SetupGet(d => d.Devices).Returns([]);
        builder.RegisterInstance(devices.Object).As<IDeviceManager>();
        builder.RegisterInstance(preferences ?? new MemoryPreferences()).As<IPreferencesService>();
        builder.RegisterInstance(new Mock<IDialogService>().Object).As<IDialogService>();
        builder.RegisterInstance(new Mock<ITranslationService>().Object).As<ITranslationService>();
        builder.RegisterInstance(new Mock<BrickController2.PlatformServices.Localization.ILocalizationService>().Object).As<BrickController2.PlatformServices.Localization.ILocalizationService>();
        builder.RegisterModule(module ?? new MqttModule()); // no other block is registered: the module stands alone
        return builder.Build();
    }

    [Fact]
    public void Module_RegistersTenRows_InTheMqttGroup_FromOrder300()
    {
        using var container = BuildContainer();

        var rows = container.Resolve<IEnumerable<ISettingsItem>>().ToArray();

        rows.Should().HaveCount(10);
        rows.Select(r => r.GroupId).Should().OnlyContain(g => g == "MQTT");
        rows.Select(r => r.Order).Should().OnlyContain(o => o >= 300);
    }

    [Fact]
    public void Module_GivesTheClientServiceTheLoggerFactory()
    {
        var factory = new Mock<ILoggerFactory>();
        factory.Setup(f => f.CreateLogger(It.IsAny<string>())).Returns(Mock.Of<ILogger>());
        var builder = new ContainerBuilder();
        builder.RegisterInstance(factory.Object).As<ILoggerFactory>();
        builder.RegisterInstance(new Mock<IDeviceManager>().Object).As<IDeviceManager>();
        builder.RegisterInstance(new MemoryPreferences()).As<IPreferencesService>();
        builder.RegisterInstance(new Mock<IDialogService>().Object).As<IDialogService>();
        builder.RegisterInstance(new Mock<ITranslationService>().Object).As<ITranslationService>();
        builder.RegisterInstance(new Mock<BrickController2.PlatformServices.Localization.ILocalizationService>().Object).As<BrickController2.PlatformServices.Localization.ILocalizationService>();
        builder.RegisterModule<MqttModule>();
        using var container = builder.Build();

        container.Resolve<MqttClientService>();

        factory.Verify(f => f.CreateLogger(typeof(MqttClientService).FullName!), Times.Once);
    }

    [Fact]
    public void Module_RealLoggerFactory_ResolvesWithoutCircularDependency_AndForwardsOnlyForeignCategories()
    {
        using var container = BuildContainer(realLoggerFactory: true);

        // LoggerFactory -> MqttLoggerProvider -> MqttLogPipeline -> outbox/settings: that graph must not lead back to an ILogger,
        // although MqttClientService itself takes a logger.
        var factory = container.Resolve<ILoggerFactory>();
        container.Resolve<IMqttClientService>();
        var queue = container.Resolve<OutgoingQueue>();
        queue.SetActive(true);
        queue.SetConnected(true);
        container.Resolve<IMqttSettings>().LogLevel = MqttLogLevelSetting.Debug;
        container.Resolve<MqttLogPipeline>().Start();

        factory.CreateLogger("Some.Category").LogError("foreign");
        factory.CreateLogger(typeof(MqttClientService).FullName!).LogError("own category: the loop guard drops it");

        var published = new List<MqttOutgoing>();
        while (queue.Reader.TryRead(out var message))
        {
            published.Add(message);
        }

        published.Should().ContainSingle().Which.Payload.Should().Contain("foreign");
    }

    [Fact]
    public void Module_StaysOffByDefault_AndOpensNoConnection()
    {
        using var container = BuildContainer();

        foreach (var startable in container.Resolve<IEnumerable<IStartable>>())
        {
            startable.Start();
        }

        container.Resolve<IMqttClientService>().Status.State.Should().Be(MqttState.Stopped);
        container.Resolve<IMqttTransport>().IsConnected.Should().BeFalse();
        container.Resolve<OutgoingQueue>().IsActive.Should().BeFalse();
    }

    [Fact]
    public void Module_ServicesAreSingletons_AndTheQueueIsShared()
    {
        using var container = BuildContainer();

        container.Resolve<IMqttClientService>().Should().BeSameAs(container.Resolve<MqttClientService>());
        container.Resolve<IMqttOutbox>().Should().BeSameAs(container.Resolve<OutgoingQueue>());
        container.Resolve<MqttLogPipeline>().Should().BeSameAs(container.Resolve<IEnumerable<IMqttFeature>>().OfType<MqttLogPipeline>().Single());
    }

    [Fact]
    public void Module_RegistersFourFeaturesAndTheLoggerProvider()
    {
        using var container = BuildContainer();

        container.Resolve<IEnumerable<IMqttFeature>>().Select(f => f.GetType()).Should().Equal(typeof(StatusPublisher), typeof(DevicePublisher), typeof(DiscoveryPublisher), typeof(MqttLogPipeline));
        container.Resolve<IEnumerable<ILoggerProvider>>().Should().ContainSingle(p => p is MqttLoggerProvider);
    }

    [Fact]
    public void Module_RegistersTheGroupSummary_ForTheMqttGroup_WithoutTheControlModule()
    {
        using var container = BuildContainer();

        var summary = container.Resolve<IEnumerable<ISettingsGroupSummary>>().Should().ContainSingle().Subject;

        summary.Should().BeOfType<MqttGroupSummary>();
        summary.GroupId.Should().Be("MQTT");
        // MQTT is off by default
        summary.Summary.Should().Be("off");
    }

    [Fact]
    public void Module_EnabledWithoutBroker_ReportsAnError_WithoutNetwork()
    {
        var preferences = new MemoryPreferences();
        preferences.Set("Enabled", true, "Mqtt");
        using var container = BuildContainer(preferences);

        var service = container.Resolve<IMqttClientService>();
        service.RestartAsync().GetAwaiter().GetResult();

        service.Status.Should().Be(new MqttStatus(MqttState.Error, "no broker configured"));
    }

    [Fact]
    public void Module_DispatchHook_IsUsedByTheRows_InsteadOfMainThread()
    {
        var preferences = new MemoryPreferences();
        var dispatched = 0;
        using var container = BuildContainer(preferences, new MqttModule(action => { dispatched++; action(); }));
        var row = container.Resolve<IEnumerable<ISettingsItem>>().First();
        row.Attach();

        // switching on without a broker moves the client from Stopped to Error; the row reports that through its dispatcher
        preferences.Set("Enabled", true, "Mqtt");
        container.Resolve<IMqttClientService>().RestartAsync().GetAwaiter().GetResult();

        dispatched.Should().BeGreaterThan(0);
        row.Detach();
    }
}
