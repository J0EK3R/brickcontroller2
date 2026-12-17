// Autofac registrations of the channel value publishing (stage 2 of the MQTT client; needs the output observer hook).
using System;
using Autofac;
using BrickController2.Extensions;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Publishing;
using BrickController2.Mqtt.Settings;
using Microsoft.Maui.ApplicationModel;

namespace BrickController2.Mqtt.DI;

/// <summary>
/// Registers the publisher of the channel values, its setting and its settings row. Register it directly after
/// <see cref="MqttModule"/>: the features start in registration order, the values start after status and devices.
/// Needs the core hook <c>DeviceOutputObservers</c> (branch PR/vicocz/output-observer); without it the block does not compile.
/// </summary>
public sealed class MqttValuesModule : Module
{
    /// <inheritdoc />
    protected override void Load(ContainerBuilder builder)
    {
        builder.RegisterType<MqttValuesSettings>().As<IMqttValuesSettings>().SingleInstance();

        // one instance serves as feature (started by the client service) and as flag (read by the info publisher)
        builder.RegisterType<OutputValuePublisher>().As<IMqttFeature>().As<IMqttFeatureFlag>().SingleInstance();

        var dispatch = TypedParameter.From<Action<Action>>(MainThread.BeginInvokeOnMainThread);
        builder.RegisterSettingsItem<MqttPublishValuesSettingsItem>().WithParameter(dispatch);
    }
}
