// Publishes the application info topic (the status topic itself is handled by the client service).
using System;
using System.Collections.Generic;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Settings;

namespace BrickController2.Mqtt.Publishing;

/// <summary>
/// Publishes <c>P/info</c> (retained JSON) after every (re)connect.
/// </summary>
public sealed class StatusPublisher : IMqttFeature
{
    private readonly IMqttOutbox _outbox;
    private readonly MqttTopics _topics;
    private readonly IMqttSettings _settings;
    private readonly IMqttEnvironment _environment;
    private readonly TimeProvider _time;
    private readonly IReadOnlyList<IMqttFeatureFlag> _flags;
    private readonly IMqttControlSettings? _control;
    private DateTimeOffset _started;

    /// <summary>
    /// Creates the publisher.
    /// </summary>
    /// <param name="outbox">Where messages are queued.</param>
    /// <param name="topics">Topic builder.</param>
    /// <param name="settings">Source of client id and log level.</param>
    /// <param name="environment">Source of version and platform.</param>
    /// <param name="time">Clock.</param>
    /// <param name="flags">Optional features of other blocks that switch a flag of <c>features</c> in the info payload.</param>
    /// <param name="control">Setting of the control source (announces the hold limit); null when that block is not part of the build.</param>
    public StatusPublisher(
        IMqttOutbox outbox,
        MqttTopics topics,
        IMqttSettings settings,
        IMqttEnvironment environment,
        TimeProvider time,
        IEnumerable<IMqttFeatureFlag> flags,
        IMqttControlSettings? control = null)
    {
        _control = control;
        _flags = [.. flags];
        _outbox = outbox;
        _topics = topics;
        _settings = settings;
        _environment = environment;
        _time = time;
    }

    /// <inheritdoc />
    public void Start() => _started = _time.GetUtcNow();

    /// <inheritdoc />
    public void Stop()
    {
        // nothing to detach
    }

    // Current state of the registered flags by name (a later flag of the same name wins).
    private Dictionary<string, bool> FlagValues()
    {
        var values = new Dictionary<string, bool>();
        foreach (var flag in _flags)
        {
            values[flag.Name] = flag.IsEnabled;
        }

        return values;
    }

    /// <inheritdoc />
    public void PublishSnapshot()
    {
        var payload = MqttPayloads.AppInfo(
            _environment.Version,
            _environment.Platform,
            _settings.ClientId,
            _started,
            _settings.LogLevel != MqttLogLevelSetting.Off,
            FlagValues(),
            _control is { AllowControl: true } ? _control.MaxHoldSeconds : null);
        _outbox.Enqueue(new MqttOutgoing(_topics.Info, payload, 1, true));
    }
}
