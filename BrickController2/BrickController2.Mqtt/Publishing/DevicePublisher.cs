// Publishes the device list and the state, battery and info topics of every device (change-only).
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using BrickController2.DeviceManagement;
using BrickController2.Mqtt.Connection;

namespace BrickController2.Mqtt.Publishing;

/// <summary>
/// Observes <see cref="IDeviceManager.Devices"/> and each <see cref="Device"/> and queues the retained topics of the contract.
/// Event handlers only format the payload and enqueue it (never block, never touch the network). A payload is queued only
/// when it differs from the last one sent for the topic; a snapshot (after a reconnect) sends everything again.
/// </summary>
public sealed class DevicePublisher : IMqttFeature
{
    private readonly IDeviceManager _deviceManager;
    private readonly IMqttOutbox _outbox;
    private readonly MqttTopics _topics;
    private readonly object _lock = new();
    private readonly Dictionary<string, string> _lastPayloads = [];
    private readonly List<Device> _observed = [];
    private bool _running;

    /// <summary>
    /// Creates the publisher.
    /// </summary>
    /// <param name="deviceManager">The device manager to observe.</param>
    /// <param name="outbox">Where messages are queued.</param>
    /// <param name="topics">Topic builder.</param>
    public DevicePublisher(IDeviceManager deviceManager, IMqttOutbox outbox, MqttTopics topics)
    {
        _deviceManager = deviceManager;
        _outbox = outbox;
        _topics = topics;
    }

    /// <inheritdoc />
    public void Start()
    {
        lock (_lock)
        {
            _running = true;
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
        }
    }

    /// <inheritdoc />
    public void PublishSnapshot()
    {
        lock (_lock)
        {
            // Forget what was sent: the broker may have lost its retained data or the client was away.
            _lastPayloads.Clear();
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

    // A removed device leaves no stale retained data: empty retained payloads delete the topics at the broker.
    private void ClearTopics(Device device)
    {
        var tid = MqttTopics.ToTopicId(device.Id);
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
