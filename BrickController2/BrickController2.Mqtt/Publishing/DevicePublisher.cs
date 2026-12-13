// Publishes the device list and the state, battery and info topics of every device (change-only).
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using BrickController2.DeviceManagement;
using BrickController2.Mqtt.Connection;
using BrickController2.UI.Services.Preferences;

namespace BrickController2.Mqtt.Publishing;

/// <summary>
/// Observes <see cref="IDeviceManager.Devices"/> and each <see cref="Device"/> and queues the retained topics of the contract.
/// Event handlers only format the payload and enqueue it (never block, never touch the network). A payload is queued only
/// when it differs from the last one sent for the topic; a snapshot (after a reconnect) sends everything again.
/// The topic ids that were published for the current prefix are stored in the preferences: a device that was removed
/// while the broker was unreachable (or MQTT was off) gets its retained topics cleared by the next snapshot.
/// </summary>
public sealed class DevicePublisher : IMqttFeature
{
    private const string PreferencesSection = "Mqtt";

    private readonly IDeviceManager _deviceManager;
    private readonly IMqttOutbox _outbox;
    private readonly MqttTopics _topics;
    private readonly IPreferencesService _preferences;
    private readonly object _lock = new();
    private readonly Dictionary<string, string> _lastPayloads = [];
    private readonly List<Device> _observed = [];
    private readonly HashSet<string> _published = [];
    private bool _running;

    /// <summary>
    /// Creates the publisher.
    /// </summary>
    /// <param name="deviceManager">The device manager to observe.</param>
    /// <param name="outbox">Where messages are queued.</param>
    /// <param name="topics">Topic builder.</param>
    /// <param name="preferences">Storage of the topic ids that were published (section "Mqtt").</param>
    public DevicePublisher(IDeviceManager deviceManager, IMqttOutbox outbox, MqttTopics topics, IPreferencesService preferences)
    {
        _deviceManager = deviceManager;
        _outbox = outbox;
        _topics = topics;
        _preferences = preferences;
    }

    /// <inheritdoc />
    public void Start()
    {
        lock (_lock)
        {
            _running = true;
            LoadPublished();
            _deviceManager.Devices.CollectionChanged += OnDevicesChanged;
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
            foreach (var device in _observed)
            {
                device.PropertyChanged -= OnDevicePropertyChanged;
            }

            _observed.Clear();
            _lastPayloads.Clear();
            _published.Clear();
        }
    }

    /// <inheritdoc />
    public void PublishSnapshot()
    {
        lock (_lock)
        {
            // Forget what was sent: the broker may have lost its retained data or the client was away.
            _lastPayloads.Clear();
            ClearVanishedDevices();
            PublishDeviceList();
            foreach (var device in _observed)
            {
                PublishAllTopics(device);
            }
        }
    }

    // Collection changes (add, remove, reset, move): compare the observed devices with the current list.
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
                ClearTopics(removed);
            }

            foreach (var added in current.Except(_observed).ToList())
            {
                Attach(added);
                PublishAllTopics(added);
            }

            // Removed ids stay in the stored set until the next snapshot: the clearing messages above are lost
            // when the connection is down, the snapshot repeats them.
            RememberObserved();

            PublishDeviceList();
        }
    }

    private void OnDevicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not Device device)
        {
            return;
        }

        lock (_lock)
        {
            if (!_running)
            {
                return;
            }

            switch (e.PropertyName)
            {
                case nameof(Device.DeviceState):
                    PublishState(device);
                    break;
                case nameof(Device.BatteryVoltage):
                    PublishBattery(device);
                    break;
                case nameof(Device.Name):
                    PublishInfo(device);
                    PublishDeviceList();
                    break;
                case nameof(Device.FirmwareVersion) or nameof(Device.HardwareVersion) or nameof(Device.OutputLevel):
                    PublishInfo(device);
                    break;
                case null or "":
                    // "everything changed"
                    PublishAllTopics(device);
                    break;
            }
        }
    }

    private void Attach(Device device)
    {
        device.PropertyChanged += OnDevicePropertyChanged;
        _observed.Add(device);
    }

    private void PublishAllTopics(Device device)
    {
        PublishInfo(device);
        PublishState(device);
        PublishBattery(device);
    }

    private void PublishDeviceList() => Publish(_topics.Devices, MqttPayloads.DeviceList(_observed));

    private void PublishState(Device device)
        => Publish(_topics.DeviceState(MqttTopics.ToTopicId(device.Id)), device.DeviceState.ToString());

    private void PublishBattery(Device device)
        => Publish(_topics.DeviceBattery(MqttTopics.ToTopicId(device.Id)), MqttPayloads.Battery(device.BatteryVoltage));

    private void PublishInfo(Device device)
        => Publish(_topics.DeviceInfo(MqttTopics.ToTopicId(device.Id)), MqttPayloads.DeviceInfo(device));

    private string PublishedKey => $"PublishedDevices:{_topics.Prefix}";

    // Reads the stored topic ids of the current prefix. Caller holds the lock.
    private void LoadPublished()
    {
        _published.Clear();
        foreach (var tid in _preferences.Get(PublishedKey, string.Empty, PreferencesSection).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            _published.Add(tid);
        }
    }

    private void SavePublished()
        => _preferences.Set(PublishedKey, string.Join('\n', _published.Order(StringComparer.Ordinal)), PreferencesSection);

    // Adds the ids of all observed devices to the stored set (written only when it changed). Caller holds the lock.
    private void RememberObserved()
    {
        var before = _published.Count;
        _published.UnionWith(_observed.Select(d => MqttTopics.ToTopicId(d.Id)));
        if (_published.Count != before)
        {
            SavePublished();
        }
    }

    // Snapshot after a (re)connect: ids that were published earlier but belong to no current device lose their retained
    // topics (the device was removed while the clearing message could not be sent); then the stored set equals the current one.
    private void ClearVanishedDevices()
    {
        var current = _observed.Select(d => MqttTopics.ToTopicId(d.Id)).ToHashSet();
        foreach (var vanished in _published.Where(tid => !current.Contains(tid)).ToList())
        {
            ClearTopics(vanished);
        }

        if (!_published.SetEquals(current))
        {
            _published.Clear();
            _published.UnionWith(current);
            SavePublished();
        }
    }

    // A removed device leaves no stale retained data: empty retained payloads delete the topics at the broker.
    private void ClearTopics(Device device) => ClearTopics(MqttTopics.ToTopicId(device.Id));

    private void ClearTopics(string tid)
    {
        foreach (var topic in new[] { _topics.DeviceState(tid), _topics.DeviceBattery(tid), _topics.DeviceInfo(tid) })
        {
            _lastPayloads.Remove(topic);
            _outbox.Enqueue(new MqttOutgoing(topic, string.Empty, 1, true));
        }
    }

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
