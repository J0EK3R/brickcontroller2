// Autofac registrations of the MQTT control source (stage 3 of the MQTT client; needs the core hook play-stop-all).
using System;
using Autofac;
using BrickController2.Extensions;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Control;
using BrickController2.Mqtt.Play;
using BrickController2.Mqtt.Publishing;
using BrickController2.Mqtt.Settings;
using BrickController2.PlatformServices.InputDeviceService;
using Microsoft.Maui.ApplicationModel;

namespace BrickController2.Mqtt.DI;

/// <summary>
/// Registers the control source: the "MQTT 1" input device service, the feature that feeds it, the stop-all action, the
/// setting and its settings row. Register it after <see cref="MqttModule"/> (the feature starts after the publishers).
/// Needs the core hooks <c>DeviceOutputObservers</c>/<c>Device.ApplyOutput</c> (branch PR/vicocz/output-observer) and
/// <c>ActivePlayLogics</c> (branch PR/vicocz/play-stop-all) and <c>ActivePlayLogics.Current/Changed</c> (branch PR/vicocz/play-observer); without them the block does not compile.
/// Control is off by default: without the setting no controller exists and nothing is subscribed.
/// </summary>
public sealed class MqttControlModule : Module
{
    private readonly Action<Action> _dispatch;

    /// <summary>
    /// Creates the module with the MAUI behaviour (the platform heads use this constructor; the generic
    /// <c>RegisterModule&lt;T&gt;()</c> needs it).
    /// </summary>
    public MqttControlModule() : this(null)
    {
    }

    /// <summary>
    /// Creates the module. The optional hook is for hosts without MAUI Essentials; the platform heads pass nothing and
    /// keep the MAUI behaviour.
    /// </summary>
    /// <param name="dispatch">Runs an action on the UI thread (default: <c>MainThread.BeginInvokeOnMainThread</c>).</param>
    public MqttControlModule(Action<Action>? dispatch)
    {
        _dispatch = dispatch ?? MainThread.BeginInvokeOnMainThread;
    }

    /// <inheritdoc />
    protected override void Load(ContainerBuilder builder)
    {
        builder.RegisterType<MqttControlSettings>().As<IMqttControlSettings>().SingleInstance();
        builder.RegisterType<MqttControlGate>().AsSelf().As<IMqttControlGate>().SingleInstance();

        // Same registration as the core helper for input device services (that helper is internal): IStartable makes the
        // container create the service at once, and its constructor registers it with the input device manager.
        builder.RegisterType<MqttInputDeviceService>().AsSelf().As<IInputDeviceService>().As<IStartable>().SingleInstance();

        // events and device changes belong on the UI thread, like the gamepads
        var dispatch = TypedParameter.From(_dispatch);
        builder.RegisterType<MqttStopAllAction>().AsSelf().WithParameter(dispatch).SingleInstance();

        // creation info: the play source reads the core registry (hook play-observer), the publisher is a feature of the client service
        builder.RegisterType<ActivePlayLogicsPlayInfoSource>().As<IMqttPlayInfoSource>().SingleInstance();
        builder.RegisterType<PlayInfoPublisher>().As<IMqttFeature>().SingleInstance();

        // one instance serves as feature (started by the client service), subscriber (found by it) and flag (read by the info publisher)
        builder.RegisterType<MqttControlFeature>().AsSelf().As<IMqttFeature>().As<IMqttFeatureFlag>().WithParameter(dispatch).SingleInstance();

        builder.RegisterSettingsItem<MqttAllowControlSettingsItem>().WithParameter(dispatch);
        builder.RegisterSettingsItem<MqttMaxHoldSettingsItem>().WithParameter(dispatch);
    }
}
