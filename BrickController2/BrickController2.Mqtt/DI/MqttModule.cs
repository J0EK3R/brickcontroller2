// Autofac registrations of the MQTT client (the only hook the platform heads need).
using System;
using Autofac;
using BrickController2.Extensions;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Localization;
using BrickController2.Mqtt.Publishing;
using BrickController2.Mqtt.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.ApplicationModel;

namespace BrickController2.Mqtt.DI;

/// <summary>
/// Registers everything of the MQTT client. The client is switched off by default and opens no socket until the user
/// enables it. The module has no decorators, so its position in the platform heads does not matter (they register it last).
/// </summary>
public sealed class MqttModule : Module
{
    private readonly Action<Action> _dispatch;

    /// <summary>
    /// Creates the module with the MAUI behaviour (the platform heads use this constructor; the generic
    /// <c>RegisterModule&lt;T&gt;()</c> needs it).
    /// </summary>
    public MqttModule() : this(null)
    {
    }

    /// <summary>
    /// Creates the module. The optional hook is for hosts without MAUI Essentials; the platform heads pass nothing and
    /// keep the MAUI behaviour.
    /// </summary>
    /// <param name="dispatch">Runs an action on the UI thread (default: <c>MainThread.BeginInvokeOnMainThread</c>).</param>
    public MqttModule(Action<Action>? dispatch)
    {
        _dispatch = dispatch ?? MainThread.BeginInvokeOnMainThread;
    }

    /// <inheritdoc />
    protected override void Load(ContainerBuilder builder)
    {
        RegisterConnection(builder);
        RegisterPublishers(builder);
        RegisterSettings(builder);
    }

    /// <summary>
    /// Transport, queue and the client service (an <see cref="IStartable"/>: created when the container is built).
    /// </summary>
    private static void RegisterConnection(ContainerBuilder builder)
    {
        builder.RegisterInstance(TimeProvider.System).As<TimeProvider>().SingleInstance().IfNotRegistered(typeof(TimeProvider));
        builder.RegisterInstance<Func<double>>(() => Random.Shared.NextDouble()).SingleInstance();
        builder.RegisterType<MqttNetTransport>().As<IMqttTransport>().SingleInstance();
        builder.RegisterType<OutgoingQueue>().AsSelf().As<IMqttOutbox>().SingleInstance();
        builder.RegisterType<MqttTopics>().AsSelf().SingleInstance();
        builder.RegisterType<MqttClientService>().AsSelf().As<IMqttClientService>().As<IStartable>().SingleInstance();
    }

    /// <summary>
    /// The features (publishers) and the ILogger hook. Registration order is the start order.
    /// </summary>
    private static void RegisterPublishers(ContainerBuilder builder)
    {
        builder.RegisterType<StatusPublisher>().As<IMqttFeature>().SingleInstance();
        builder.RegisterType<DevicePublisher>().As<IMqttFeature>().SingleInstance();

        // one instance serves as feature, subscriber (HA birth topic; found by the client service) and flag (info topic)
        builder.RegisterType<DiscoveryPublisher>().As<IMqttFeature>().As<IMqttFeatureFlag>().SingleInstance();
        builder.RegisterType<MqttLogPipeline>().AsSelf().As<IMqttFeature>().SingleInstance();

        // The app's ILoggerFactory collects the ILoggerProvider registrations of the container.
        builder.RegisterType<MqttLoggerProvider>().As<ILoggerProvider>().SingleInstance();
    }

    /// <summary>
    /// Settings storage and the ten rows of the settings page (#317 mechanism, no page code is touched).
    /// Client events come from background threads, so the rows get the UI thread dispatcher.
    /// </summary>
    private void RegisterSettings(ContainerBuilder builder)
    {
        builder.RegisterType<MauiMqttEnvironment>().As<IMqttEnvironment>().SingleInstance();
        builder.RegisterType<MqttSettings>().As<IMqttSettings>().SingleInstance();
        builder.RegisterType<MqttTexts>().AsSelf().SingleInstance();
        builder.RegisterType<MqttDiscoverySettings>().As<IMqttDiscoverySettings>().SingleInstance();
        builder.RegisterType<MqttSecretStore>().As<ISecretStore>().SingleInstance();

        var dispatch = TypedParameter.From(_dispatch);
        builder.RegisterSettingsItem<MqttEnabledSettingsItem>().WithParameter(dispatch);
        builder.RegisterSettingsItem<MqttBrokerSettingsItem>().WithParameter(dispatch);
        builder.RegisterSettingsItem<MqttTlsSettingsItem>().WithParameter(dispatch);
        builder.RegisterSettingsItem<MqttUserSettingsItem>().WithParameter(dispatch);
        builder.RegisterSettingsItem<MqttPasswordSettingsItem>().WithParameter(dispatch);
        builder.RegisterSettingsItem<MqttPrefixSettingsItem>().WithParameter(dispatch);
        builder.RegisterSettingsItem<MqttClientIdSettingsItem>().WithParameter(dispatch);
        builder.RegisterSettingsItem<MqttLogLevelSettingsItem>().WithParameter(dispatch);
        builder.RegisterSettingsItem<MqttDiscoverySettingsItem>().WithParameter(dispatch);
        builder.RegisterSettingsItem<MqttDiscoveryPrefixSettingsItem>().WithParameter(dispatch);
        // The summary line of the collapsed group; the control switch (MqttControlModule) is optional for it.
        builder.RegisterSettingsGroupSummary<MqttGroupSummary>().WithParameter(dispatch);
    }
}
