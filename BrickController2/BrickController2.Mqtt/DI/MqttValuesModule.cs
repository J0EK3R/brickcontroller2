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
    private readonly Action<Action> _dispatch;

    /// <summary>
    /// Creates the module with the MAUI behaviour (the platform heads use this constructor; the generic
    /// <c>RegisterModule&lt;T&gt;()</c> needs it).
    /// </summary>
    public MqttValuesModule() : this(null)
    {
    }

    /// <summary>
    /// Creates the module. The optional hook is for hosts without MAUI Essentials; the platform heads pass nothing and
    /// keep the MAUI behaviour.
    /// </summary>
    /// <param name="dispatch">Runs an action on the UI thread (default: <c>MainThread.BeginInvokeOnMainThread</c>).</param>
    public MqttValuesModule(Action<Action>? dispatch)
    {
        _dispatch = dispatch ?? MainThread.BeginInvokeOnMainThread;
    }

    /// <inheritdoc />
    protected override void Load(ContainerBuilder builder)
    {
        builder.RegisterType<MqttValuesSettings>().As<IMqttValuesSettings>().SingleInstance();

        // one instance serves as feature (started by the client service) and as flag (read by the info publisher)
        builder.RegisterType<OutputValuePublisher>().As<IMqttFeature>().As<IMqttFeatureFlag>().SingleInstance();

        var dispatch = TypedParameter.From(_dispatch);
        builder.RegisterSettingsItem<MqttPublishValuesSettingsItem>().WithParameter(dispatch);
    }
}
