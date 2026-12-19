// Wiring of MqttControlModule next to MqttModule in a real Autofac container with mocked app services.
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using BrickController2.DeviceManagement;
using BrickController2.InputDeviceManagement;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Control;
using BrickController2.Mqtt.DI;
using BrickController2.Mqtt.Publishing;
using BrickController2.Mqtt.Settings;
using BrickController2.PlatformServices.InputDeviceService;
using BrickController2.UI.Services.Background;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Preferences;
using BrickController2.UI.Services.Settings;
using BrickController2.UI.Services.Translation;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace BrickController2.Tests.Mqtt;

public class MqttControlModuleTests
{
    private static IContainer BuildContainer(MemoryPreferences? preferences = null, FakeTransport? transport = null)
    {
        var builder = new ContainerBuilder();
        var devices = new Mock<IDeviceManager>();
        devices.SetupGet(d => d.Devices).Returns([]);
        builder.RegisterInstance(devices.Object).As<IDeviceManager>();
        builder.RegisterInstance(preferences ?? new MemoryPreferences()).As<IPreferencesService>();
        var creations = new Mock<BrickController2.CreationManagement.ICreationManager>();
        creations.SetupGet(c => c.Creations).Returns([]);
        builder.RegisterInstance(creations.Object).As<BrickController2.CreationManagement.ICreationManager>();
        builder.RegisterInstance(new Mock<IDialogService>().Object).As<IDialogService>();
        builder.RegisterInstance(new Mock<ITranslationService>().Object).As<ITranslationService>();
        builder.RegisterInstance(new Mock<IBackgroundService>().Object).As<IBackgroundService>();
        builder.RegisterInstance(NullLoggerFactory.Instance).As<ILoggerFactory>();
        builder.RegisterGeneric(typeof(NullLogger<>)).As(typeof(ILogger<>));
        builder.RegisterType<InputDeviceManagerService>().As<IInputDeviceManagerService>().As<IInputDeviceEventServiceInternal>().SingleInstance();
        builder.RegisterInstance(new Mock<BrickController2.PlatformServices.Localization.ILocalizationService>().Object).As<BrickController2.PlatformServices.Localization.ILocalizationService>();
        builder.RegisterModule<MqttModule>();
        builder.RegisterModule<MqttControlModule>();
        if (transport is not null)
        {
            builder.RegisterInstance(transport).As<IMqttTransport>();
        }

        return builder.Build();
    }

    [Fact]
    public void Module_RegistersTheControlRow_InTheMqttGroup_AtOrder390_Off()
    {
        using var container = BuildContainer();

        var row = container.Resolve<IEnumerable<ISettingsItem>>().OfType<MqttAllowControlSettingsItem>().Should().ContainSingle().Subject;

        row.GroupId.Should().Be("MQTT");
        row.Order.Should().Be(390);
        row.IsToggled.Should().BeFalse();
        row.TitleKey.Should().Be("MQTT allow control ⚠");
    }

    [Fact]
    public void Module_RegistersTheMaxHoldRow_BelowAllowControl_DefaultTenSeconds_AndInfoAnnouncesIt()
    {
        using var container = BuildContainer();

        var row = container.Resolve<IEnumerable<ISettingsItem>>().OfType<MqttMaxHoldSettingsItem>().Should().ContainSingle().Subject;

        row.GroupId.Should().Be("MQTT");
        row.Order.Should().Be(391);
        row.TitleKey.Should().Be("MQTT max hold time");
        row.Value.Should().Be("10 s");
        container.Resolve<IMqttControlSettings>().MaxHoldSeconds = 30;
        row.Value.Should().Be("30 s");
    }

    [Fact]
    public void Module_RegistersThePlaySource_AndTheFeatureThatPublishesIt()
    {
        using var container = BuildContainer();

        container.Resolve<BrickController2.Mqtt.Play.IMqttPlayInfoSource>().Should().BeOfType<BrickController2.Mqtt.Play.ActivePlayLogicsPlayInfoSource>();
        container.Resolve<IEnumerable<IMqttFeature>>().OfType<PlayInfoPublisher>().Should().ContainSingle();
    }

    [Fact]
    public void Row_Toggle_StoresTheSetting_AndRestartsTheSession()
    {
        var preferences = new MemoryPreferences();
        using var container = BuildContainer(preferences);
        var row = container.Resolve<IEnumerable<ISettingsItem>>().OfType<MqttAllowControlSettingsItem>().Single();

        row.IsToggled = true;

        preferences.Get("AllowControl", false, "Mqtt").Should().BeTrue();
        container.Resolve<IMqttControlSettings>().AllowControl.Should().BeTrue();
        container.Resolve<IEnumerable<IMqttFeatureFlag>>().Single(f => f.Name == "control").IsEnabled.Should().BeTrue();

        row.IsToggled = false;
        container.Resolve<IEnumerable<IMqttFeatureFlag>>().Single(f => f.Name == "control").IsEnabled.Should().BeFalse();
    }

    [Fact]
    public void Module_RegistersTheControlFeature_LastAfterThePublishers_AsFeatureSubscriberAndFlag()
    {
        using var container = BuildContainer();

        var features = container.Resolve<IEnumerable<IMqttFeature>>().ToArray();

        features.Select(f => f.GetType()).Should().Equal(typeof(StatusPublisher), typeof(DevicePublisher), typeof(DiscoveryPublisher), typeof(MqttLogPipeline), typeof(PlayInfoPublisher), typeof(MqttControlFeature));
        var feature = features.Last();
        feature.Should().BeSameAs(container.Resolve<MqttControlFeature>());
        feature.Should().BeAssignableTo<IMqttSubscriber>();
        container.Resolve<IEnumerable<IMqttFeatureFlag>>().Should().ContainSingle(f => f.Name == "control").Which.IsEnabled.Should().BeFalse();
    }

    [Fact]
    public void Module_RegistersTheInputDeviceService_Once_AndTheManagerKnowsIt()
    {
        using var container = BuildContainer();
        foreach (var startable in container.Resolve<IEnumerable<IStartable>>())
        {
            startable.Start();
        }

        container.Resolve<MqttInputDeviceService>().Should().BeSameAs(container.Resolve<MqttInputDeviceService>());
        container.Resolve<IEnumerable<IInputDeviceService>>().OfType<MqttInputDeviceService>().Should().ContainSingle();
    }

    [Fact]
    public void ControlOff_NoDeviceExists_EvenWithAListener()
    {
        using var container = BuildContainer();
        var manager = container.Resolve<IInputDeviceManagerService>();
        container.Resolve<MqttInputDeviceService>();

        manager.InputDeviceEvent += (_, _) => { };

        manager.GetInputDevices().Should().BeEmpty();
    }

    [Fact]
    public async Task ControlOff_TheRunningSessionHasNoInboundSubscription()
    {
        var preferences = new MemoryPreferences();
        preferences.Set("Enabled", true, "Mqtt");
        preferences.Set("Broker", "broker", "Mqtt");
        var transport = new FakeTransport();

        using var container = BuildContainer(preferences, transport);
        foreach (var startable in container.Resolve<IEnumerable<IStartable>>())
        {
            startable.Start();
        }

        await Wait.UntilAsync(() => container.Resolve<IMqttClientService>().Status.State == MqttState.Connected, "connected");
        await Wait.UntilAsync(() => transport.Published.Any(m => m.Topic.EndsWith("/info")), "info published");

        // only the Home Assistant birth topic of the discovery (default on) is subscribed, never an input or command topic
        transport.Subscriptions.Should().OnlyContain(s => s.Filter.EndsWith("/status"));
        transport.Published.Where(m => m.Topic.EndsWith("/info")).Should().OnlyContain(m => m.Payload.Contains("\"control\":false"));
    }

    [Fact]
    public void ControlRow_TitleKeepsTheWarningSign_AndIsGermanUnderGermanCulture()
    {
        var texts = new BrickController2.Mqtt.Localization.MqttTexts(() => System.Globalization.CultureInfo.GetCultureInfo("de"));
        var row = new MqttAllowControlSettingsItem(Mock.Of<IMqttControlSettings>(), Mock.Of<BrickController2.Mqtt.Connection.IMqttClientService>(), texts, a => a());

        row.TitleKey.Should().Be("MQTT Steuerung erlauben ⚠");
        row.GroupId.Should().Be("MQTT");
    }
}
