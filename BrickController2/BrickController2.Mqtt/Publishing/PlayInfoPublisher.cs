// Publishes the list of creations (P/creations) and the played creation/profile (P/play) while MQTT control is allowed.
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Threading;
using BrickController2.CreationManagement;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Play;
using BrickController2.Mqtt.Settings;

namespace BrickController2.Mqtt.Publishing;

/// <summary>
/// Feature that queues the retained topics <c>P/creations</c> and <c>P/play</c>. Both names are private data and part of the control
/// feature, so they exist only while "MQTT allow control" is on; when it is off the snapshot clears them (empty retained payload).
/// <c>P/creations</c> is sent at every snapshot, when the creation list changes and on every play change (this also covers
/// renames); <c>P/play</c> at every snapshot and on every play change, debounced by <see cref="Debounce"/>. A payload is only queued
/// when it differs from the last one sent for the topic.
/// </summary>
public sealed class PlayInfoPublisher : IMqttFeature
{
    /// <summary>
    /// Quiet time after the last play change before the topics are published (a page opening raises several changes).
    /// </summary>
    public static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(300);

    private readonly IMqttOutbox _outbox;
    private readonly MqttTopics _topics;
    private readonly IMqttControlSettings _control;
    private readonly IMqttPlayInfoSource _play;
    private readonly ICreationManager _creations;
    private readonly TimeProvider _time;

    private readonly object _lock = new();
    private readonly Dictionary<string, string> _lastPayloads = [];
    private ITimer? _debounce;
    private bool _running;

    /// <summary>
    /// Creates the publisher.
    /// </summary>
    /// <param name="outbox">Where messages are queued.</param>
    /// <param name="topics">Topic builder.</param>
    /// <param name="control">The "allow control" setting.</param>
    /// <param name="play">Source of the played creation.</param>
    /// <param name="creations">The creation manager (list of creations).</param>
    /// <param name="time">Timer source of the debounce.</param>
    public PlayInfoPublisher(IMqttOutbox outbox, MqttTopics topics, IMqttControlSettings control, IMqttPlayInfoSource play, ICreationManager creations, TimeProvider time)
    {
        _outbox = outbox;
        _topics = topics;
        _control = control;
        _play = play;
        _creations = creations;
        _time = time;
    }

    /// <inheritdoc />
    public void Start()
    {
        lock (_lock)
        {
            _running = true;
            if (_control.AllowControl)
            {
                _play.Changed += OnPlayChanged;
                _creations.Creations.CollectionChanged += OnCreationsChanged;
            }
        }
    }

    /// <inheritdoc />
    public void Stop()
    {
        lock (_lock)
        {
            _running = false;
            _play.Changed -= OnPlayChanged;
            _creations.Creations.CollectionChanged -= OnCreationsChanged;
            _debounce?.Dispose();
            _debounce = null;
            _lastPayloads.Clear();
        }
    }

    /// <inheritdoc />
    public void PublishSnapshot()
    {
        lock (_lock)
        {
            if (!_running)
            {
                return;
            }

            // the broker may have lost its retained data: send everything again
            _lastPayloads.Clear();
            if (_control.AllowControl)
            {
                PublishCreations();
                PublishPlay();
            }
            else
            {
                // control is off: nothing of this may stay retained from an earlier session
                _outbox.Enqueue(new MqttOutgoing(_topics.Creations, string.Empty, 1, true));
                _outbox.Enqueue(new MqttOutgoing(_topics.Play, string.Empty, 1, true));
            }
        }
    }

    // Play changes come from the UI thread; the topics are published once the changes stopped for a moment.
    private void OnPlayChanged()
    {
        lock (_lock)
        {
            if (!_running)
            {
                return;
            }

            _debounce?.Dispose();
            _debounce = _time.CreateTimer(OnDebounceElapsed, null, Debounce, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnDebounceElapsed(object? state)
    {
        lock (_lock)
        {
            if (!_running)
            {
                return;
            }

            PublishCreations();
            PublishPlay();
        }
    }

    private void OnCreationsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        lock (_lock)
        {
            if (_running)
            {
                PublishCreations();
            }
        }
    }

    // Caller holds the lock.
    private void PublishCreations()
        => Publish(_topics.Creations, MqttPayloads.Creations(ReadCreations()));

    // Caller holds the lock.
    private void PublishPlay()
        => Publish(_topics.Play, MqttPayloads.Play(_play.Current));

    // The collections change on the UI thread while this may run on a timer thread: one more try when a change races the copy.
    private List<(string Name, IReadOnlyList<string> Profiles)> ReadCreations()
    {
        try
        {
            return Copy();
        }
        catch (InvalidOperationException)
        {
            return Copy();
        }
    }

    private List<(string Name, IReadOnlyList<string> Profiles)> Copy()
        => [.. _creations.Creations.Select(c => (c.Name, (IReadOnlyList<string>)[.. c.ControllerProfiles.Select(p => p.Name)]))];

    // Queues a retained QoS 1 message unless the topic already carries exactly this payload. Caller holds the lock.
    private void Publish(string topic, string payload)
    {
        if (_lastPayloads.TryGetValue(topic, out var last) && last == payload)
        {
            return;
        }

        _lastPayloads[topic] = payload;
        _outbox.Enqueue(new MqttOutgoing(topic, payload, 1, true));
    }
}
