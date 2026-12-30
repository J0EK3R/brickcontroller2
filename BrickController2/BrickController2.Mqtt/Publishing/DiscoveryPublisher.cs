// Publishes the Home Assistant MQTT discovery configs (retained, one per app / BC2 device) and reacts to the HA birth message.
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using BrickController2.DeviceManagement;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Control;
using BrickController2.Mqtt.Play;
using BrickController2.Mqtt.Settings;
using BrickController2.UI.Services.Preferences;

namespace BrickController2.Mqtt.Publishing;

/// <summary>
/// Feature that keeps the retained Home Assistant discovery configs (<c>&lt;dp&gt;/device/&lt;node&gt;/config</c>) in step with the app
/// and its devices. While discovery is switched off it publishes nothing, subscribes to nothing and removes what an earlier
/// session published.
/// <para>
/// The nodes that were published (with the discovery prefix and the component signature, see
/// <see cref="DiscoveryPayloads.Signature"/>) are stored in the preferences. Every snapshot clears nodes of another prefix,
/// nodes of vanished devices and everything when discovery is off, with empty retained messages, and publishes the rest again.
/// Nothing can be cleared while MQTT is off or the broker is unreachable; the next connect does it.
/// </para>
/// <para>
/// Home Assistant publishes <c>&lt;dp&gt;/status</c> = <c>online</c> (not retained) after every start; that triggers a snapshot
/// (at most once per 2 seconds). Retained messages and <c>offline</c> are ignored.
/// </para>
/// </summary>
public sealed class DiscoveryPublisher : IMqttFeature, IMqttSubscriber, IMqttFeatureFlag
{
    private const string PreferencesSection = "Mqtt";
    private const string PublishedKey = "DiscoveryPublished";
    private static readonly TimeSpan BirthMinInterval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Quiet time after the last play change before the play node is updated (published after the <c>P/play</c> topic).
    /// </summary>
    public static readonly TimeSpan PlayDebounce = TimeSpan.FromMilliseconds(500);

    private readonly IDeviceManager _deviceManager;
    private readonly IMqttOutbox _outbox;
    private readonly MqttTopics _topics;
    private readonly IPreferencesService _preferences;
    private readonly IMqttDiscoverySettings _settings;
    private readonly IMqttEnvironment _environment;
    private readonly TimeProvider _time;
    private readonly IMqttValuesSettings? _values;
    private readonly IMqttControlSettings? _control;
    private readonly IMqttPlayInfoSource? _play;

    private readonly object _lock = new();
    private readonly Dictionary<string, string> _lastPayloads = [];
    private readonly List<Device> _observed = [];
    private readonly List<MqttSubscription> _subscriptions = [];
    private string _publishedPrefix = string.Empty;
    private Dictionary<string, string> _published = [];
    private ITimer? _playDebounce;
    private long? _lastBirth;
    private bool _running;

    /// <summary>
    /// Creates the publisher.
    /// </summary>
    /// <param name="deviceManager">The device manager to observe.</param>
    /// <param name="outbox">Where messages are queued.</param>
    /// <param name="topics">Topic builder.</param>
    /// <param name="preferences">Storage of the published nodes (section "Mqtt").</param>
    /// <param name="settings">The discovery settings.</param>
    /// <param name="environment">Source of the app version.</param>
    /// <param name="time">Clock (rate limit of the birth message).</param>
    /// <param name="values">Setting of the channel values; null when that block is not part of the build (no channel sensors).</param>
    /// <param name="control">Setting of the control source; null when that block is not part of the build (no buttons).</param>
    /// <param name="play">Source of the played creation; null when that block is not part of the build (no play node).</param>
    public DiscoveryPublisher(
        IDeviceManager deviceManager,
        IMqttOutbox outbox,
        MqttTopics topics,
        IPreferencesService preferences,
        IMqttDiscoverySettings settings,
        IMqttEnvironment environment,
        TimeProvider time,
        IMqttValuesSettings? values = null,
        IMqttControlSettings? control = null,
        IMqttPlayInfoSource? play = null)
    {
        _play = play;
        _deviceManager = deviceManager;
        _outbox = outbox;
        _topics = topics;
        _preferences = preferences;
        _settings = settings;
        _environment = environment;
        _time = time;
        _values = values;
        _control = control;
    }

    /// <inheritdoc />
    public string Name => "discovery";

    /// <inheritdoc />
    public bool IsEnabled => _settings.Enabled;

    /// <inheritdoc />
    public IReadOnlyList<MqttSubscription> Subscriptions
    {
        get
        {
            lock (_lock)
            {
                return [.. _subscriptions];
            }
        }
    }

    /// <inheritdoc />
    public void Start()
    {
        lock (_lock)
        {
            _running = true;
            LoadPublished();
            _subscriptions.Clear();
            if (_settings.Enabled)
            {
                // the HA birth topic; the subscription only exists while discovery is on
                _subscriptions.Add(new MqttSubscription($"{_settings.Prefix}/status", 1));
            }

            _deviceManager.Devices.CollectionChanged += OnDevicesChanged;
            if (_settings.Enabled && _control?.AllowControl == true && _play is not null)
            {
                _play.Changed += OnPlayChanged;
            }

            foreach (var device in CurrentDevices())
            {
                Attach(device);
            }
        }
    }

    /// <inheritdoc />
    public void Stop()
    {
        lock (_lock)
        {
            _running = false;
            _deviceManager.Devices.CollectionChanged -= OnDevicesChanged;
            if (_play is not null)
            {
                _play.Changed -= OnPlayChanged;
            }

            _playDebounce?.Dispose();
            _playDebounce = null;
            foreach (var device in _observed)
            {
                device.PropertyChanged -= OnDevicePropertyChanged;
            }

            _observed.Clear();
            _lastPayloads.Clear();
            _subscriptions.Clear();
        }
    }

    /// <inheritdoc />
    public void PublishSnapshot()
    {
        lock (_lock)
        {
            // a snapshot that races Stop must not queue stale configs (and rewrite the stored nodes) after the session ended
            if (!_running)
            {
                return;
            }

            // the broker may have lost its retained data: send everything again
            _lastPayloads.Clear();
            var desired = _settings.Enabled ? DesiredNodes() : [];
            ClearStale(desired);
            foreach (var (node, config) in desired)
            {
                Publish(node, config);
            }

            _publishedPrefix = _settings.Prefix;
            _published = desired.ToDictionary(n => n.Key, n => n.Value.Signature);
            SavePublished();
        }
    }

    /// <inheritdoc />
    public void OnMessage(MqttReceived message, IMqttSessionActions session)
    {
        // only the live birth message counts: a retained "online" is old, "offline" needs no action
        if (message.Retain || message.Payload != "online" || message.Topic != $"{_settings.Prefix}/status")
        {
            return;
        }

        lock (_lock)
        {
            var now = _time.GetTimestamp();
            if (!_running || (_lastBirth is { } last && _time.GetElapsedTime(last, now) < BirthMinInterval))
            {
                return;
            }

            _lastBirth = now;
        }

        // HA forgot (or never saw) the configs: publish them again with everything else
        session.RequestSnapshot();
    }

    /// <inheritdoc />
    public void OnSubscribeResult(MqttSubscription subscription, bool granted)
    {
        // a refused birth subscription only means HA cannot trigger a republish; the retained configs still work
    }

    /// <inheritdoc />
    public void OnConnectionLost()
    {
        // nothing to stop: the configs are plain retained data
    }

    // ---- play node ------------------------------------------------------------------------------------------------------

    // The played profile changed (UI thread): update the play node once the changes stopped for a moment.
    private void OnPlayChanged()
    {
        lock (_lock)
        {
            if (!_running)
            {
                return;
            }

            _playDebounce?.Dispose();
            _playDebounce = _time.CreateTimer(OnPlayDebounceElapsed, null, PlayDebounce, Timeout.InfiniteTimeSpan);
        }
    }

    // Compares the entities of the played profile with the published play node: nothing when equal, a new node (cleared first, so
    // Home Assistant drops entities that vanished) when different, removal when nothing is played.
    private void OnPlayDebounceElapsed(object? state)
    {
        lock (_lock)
        {
            // another prefix than the published one: the next snapshot cleans up and publishes everything
            if (!_running || !_settings.Enabled || _publishedPrefix != _settings.Prefix)
            {
                return;
            }

            var context = Context();
            var node = DiscoveryPayloads.PlayNode(context);
            _published.TryGetValue(node, out var oldSignature);
            if (!DiscoveryPayloads.HasPlayNode(context))
            {
                if (oldSignature is not null)
                {
                    Clear(node);
                    _published.Remove(node);
                    SavePublished();
                }

                return;
            }

            var signature = DiscoveryPayloads.PlaySignature(context);
            if (oldSignature == signature)
            {
                return;
            }

            if (oldSignature is not null)
            {
                Clear(node);
            }

            Publish(node, new NodeConfig(DiscoveryPayloads.PlayDevice(context), signature));
            _published[node] = signature;
            SavePublished();
        }
    }

    // ---- device observation ---------------------------------------------------------------------------------------------

    private void OnDevicesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        lock (_lock)
        {
            if (!_running)
            {
                return;
            }

            var current = CurrentDevices();
            foreach (var removed in _observed.Except(current).ToList())
            {
                removed.PropertyChanged -= OnDevicePropertyChanged;
                _observed.Remove(removed);
                if (_settings.Enabled)
                {
                    // the stored entry stays until the next snapshot: the clearing message is lost while the connection is down
                    Clear(DiscoveryPayloads.DeviceNode(Context(), removed.Id));
                }
            }

            foreach (var added in current.Except(_observed).ToList())
            {
                Attach(added);
                PublishDevice(added);
            }
        }
    }

    private void OnDevicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not Device device)
        {
            return;
        }

        // the config holds the name and the versions; "everything changed" (null or empty name) covers all of them
        if (e.PropertyName is nameof(Device.Name) or nameof(Device.FirmwareVersion) or nameof(Device.HardwareVersion) or null or "")
        {
            lock (_lock)
            {
                if (_running)
                {
                    PublishDevice(device);
                }
            }
        }
    }

    private void Attach(Device device)
    {
        device.PropertyChanged += OnDevicePropertyChanged;
        _observed.Add(device);
    }

    // Publishes the config of one device when discovery is on and remembers the node (so a missed clear is repeated later).
    private void PublishDevice(Device device)
    {
        if (!_settings.Enabled)
        {
            return;
        }

        var context = Context();
        var node = DiscoveryPayloads.DeviceNode(context, device.Id);
        Publish(node, new NodeConfig(DiscoveryPayloads.Device(context, device), DiscoveryPayloads.Signature(context)));
        if (_publishedPrefix == _settings.Prefix && !_published.ContainsKey(node))
        {
            _published[node] = DiscoveryPayloads.Signature(context);
            SavePublished();
        }
    }

    // ---- building and sending -------------------------------------------------------------------------------------------

    private readonly record struct NodeConfig(string Payload, string Signature);

    private DiscoveryContext Context() => new(
        _settings.Prefix,
        _topics.Prefix,
        _settings.InstanceId,
        _environment.Version,
        _values?.PublishValues ?? false,
        _control?.AllowControl ?? false,
        _control?.MaxHoldSeconds ?? MqttControlOptions.DefaultHoldSeconds,
        _control?.AllowControl == true ? _play?.Current : null);

    // The configs that should exist now: the app and every observed device.
    private Dictionary<string, NodeConfig> DesiredNodes()
    {
        var context = Context();
        var signature = DiscoveryPayloads.Signature(context);
        var nodes = new Dictionary<string, NodeConfig>
        {
            [DiscoveryPayloads.AppNode(context)] = new(DiscoveryPayloads.App(context), signature),
        };
        foreach (var device in _observed)
        {
            nodes[DiscoveryPayloads.DeviceNode(context, device.Id)] = new(DiscoveryPayloads.Device(context, device), signature);
        }

        if (DiscoveryPayloads.HasPlayNode(context))
        {
            nodes[DiscoveryPayloads.PlayNode(context)] = new(DiscoveryPayloads.PlayDevice(context), DiscoveryPayloads.PlaySignature(context));
        }

        return nodes;
    }

    // Clears what the stored nodes published and the desired set no longer contains: nodes under another discovery prefix,
    // vanished devices, everything when discovery is off, and nodes whose component set changed (cleared first, then
    // published again, because HA may keep components that are merely omitted).
    private void ClearStale(Dictionary<string, NodeConfig> desired)
    {
        foreach (var (node, signature) in _published)
        {
            var samePrefix = _publishedPrefix == _settings.Prefix;
            var keep = samePrefix && desired.TryGetValue(node, out var wanted) && wanted.Signature == signature;
            if (!keep)
            {
                _outbox.Enqueue(new MqttOutgoing(DiscoveryPayloads.ConfigTopic(_publishedPrefix, node), string.Empty, 1, true));
            }
        }
    }

    // Empty retained payload: Home Assistant removes the device and its entities.
    private void Clear(string node)
    {
        var topic = DiscoveryPayloads.ConfigTopic(_settings.Prefix, node);
        _lastPayloads.Remove(topic);
        _outbox.Enqueue(new MqttOutgoing(topic, string.Empty, 1, true));
    }

    // Queues a retained QoS 1 config unless the topic already carries exactly this payload. Caller holds the lock.
    private void Publish(string node, NodeConfig config)
    {
        var topic = DiscoveryPayloads.ConfigTopic(_settings.Prefix, node);
        if (_lastPayloads.TryGetValue(topic, out var last) && last == config.Payload)
        {
            return;
        }

        _lastPayloads[topic] = config.Payload;
        _outbox.Enqueue(new MqttOutgoing(topic, config.Payload, 1, true));
    }

    // ---- stored state ---------------------------------------------------------------------------------------------------

    // Stored format: first line the discovery prefix, then one "node=signature" line per published node.
    private void LoadPublished()
    {
        _published = [];
        _publishedPrefix = string.Empty;
        var lines = _preferences.Get(PublishedKey, string.Empty, PreferencesSection).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
        {
            return;
        }

        _publishedPrefix = lines[0];
        foreach (var line in lines.Skip(1))
        {
            var parts = line.Split('=', 2);
            if (parts.Length == 2)
            {
                _published[parts[0]] = parts[1];
            }
        }
    }

    private void SavePublished()
        => _preferences.Set(
            PublishedKey,
            _published.Count == 0 && _publishedPrefix.Length == 0
                ? string.Empty
                : string.Join('\n', new[] { _publishedPrefix }.Concat(_published.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value}"))),
            PreferencesSection);

    // Copy of the device list; the collection is only changed on the UI thread, so retry once if a change races the copy.
    private List<Device> CurrentDevices()
    {
        try
        {
            return [.. _deviceManager.Devices];
        }
        catch (InvalidOperationException)
        {
            return [.. _deviceManager.Devices];
        }
    }
}
