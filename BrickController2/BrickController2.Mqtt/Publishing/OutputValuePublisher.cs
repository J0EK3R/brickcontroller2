// Publishes the actual output values of the device channels (P/device/<tid>/channel/<n>), throttled, retained.
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using BrickController2.DeviceManagement;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Settings;

namespace BrickController2.Mqtt.Publishing;

/// <summary>
/// Listens to <see cref="DeviceOutputObservers"/> and queues the values of the channels as plain numbers (QoS 0, retained so
/// a restarted subscriber gets the current value; at most one message per 100 ms and channel, see <see cref="OutputThrottler"/>).
/// When a device becomes connected every channel without a known value is reported as 0. When it leaves the connected
/// state its non-zero channels are reported as 0 and its stored values are forgotten, so a value that is applied again
/// after a reconnect is reported again. When it is removed, the retained channel topics are cleared (empty payload).
/// The snapshot after a (re)connect replays the last known values and the initial zeros.
/// The observer callback runs on playback threads (partly under core locks): it never blocks and never throws.
/// </summary>
public sealed class OutputValuePublisher : IMqttFeature, IMqttFeatureFlag, IDeviceOutputObserver
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(100);

    private readonly IDeviceManager _deviceManager;
    private readonly IMqttOutbox _outbox;
    private readonly MqttTopics _topics;
    private readonly IMqttValuesSettings _settings;
    private readonly OutputThrottler _throttler;
    private readonly object _lock = new();
    private readonly List<Device> _observed = [];
    private IDisposable? _registration;
    private volatile bool _running;

    /// <summary>
    /// Creates the publisher.
    /// </summary>
    /// <param name="deviceManager">The device manager (device list and device states).</param>
    /// <param name="outbox">Where messages are queued.</param>
    /// <param name="topics">Topic builder.</param>
    /// <param name="settings">Whether values are published at all.</param>
    /// <param name="time">Clock and timer source for the throttling.</param>
    public OutputValuePublisher(IDeviceManager deviceManager, IMqttOutbox outbox, MqttTopics topics, IMqttValuesSettings settings, TimeProvider time)
    {
        _deviceManager = deviceManager;
        _outbox = outbox;
        _topics = topics;
        _settings = settings;
        _throttler = new OutputThrottler(time, Interval, Send);
    }

    /// <inheritdoc />
    public string Name => "values";

    /// <inheritdoc />
    public bool IsEnabled => _running;

    /// <inheritdoc />
    public void Start()
    {
        lock (_lock)
        {
            if (_running || !_settings.PublishValues)
            {
                return;
            }

            _registration = DeviceOutputObservers.Add(this);
            _deviceManager.Devices.CollectionChanged += OnDevicesChanged;
            foreach (var device in CurrentDevices())
            {
                Attach(device);
            }

            _running = true;
        }
    }

    /// <inheritdoc />
    public void Stop()
    {
        lock (_lock)
        {
            _running = false;
            _registration?.Dispose();
            _registration = null;
            _deviceManager.Devices.CollectionChanged -= OnDevicesChanged;
            foreach (var device in _observed)
            {
                device.PropertyChanged -= OnDevicePropertyChanged;
            }

            _observed.Clear();
            _throttler.Reset();
        }
    }

    /// <inheritdoc />
    public void PublishSnapshot()
    {
        if (!_running)
        {
            return;
        }

        _throttler.Reset();
        foreach (var device in CurrentDevices().Where(d => d.DeviceState == DeviceState.Connected))
        {
            var tid = MqttTopics.ToTopicId(device.Id);
            foreach (var (channel, value) in DeviceOutputObservers.GetLastValues(device))
            {
                Send(tid, channel, OutputThrottler.Round(value));
                _throttler.RecordSent(tid, channel, value);
            }

            PublishInitialZeros(device);
        }
    }

    /// <summary>
    /// Hot path, called on the thread that applied the value: hands the value to the throttler (no network, no blocking).
    /// </summary>
    /// <param name="device">The device.</param>
    /// <param name="channel">The channel.</param>
    /// <param name="value">The new value.</param>
    public void OnOutputChanged(Device device, int channel, float value)
    {
        try
        {
            // values of a device that is not connected are meaningless (and would only be stale after the reconnect)
            if (!_running || !_outbox.IsConnected || device.DeviceState != DeviceState.Connected)
            {
                return;
            }

            _throttler.Offer(MqttTopics.ToTopicId(device.Id), channel, value);
        }
        catch (Exception)
        {
            // the observer contract: never disturb the output path
        }
    }

    // Formats and queues one message. Never throws (it also runs on timer threads).
    private void Send(string tid, int channel, float value)
    {
        try
        {
            var topic = $"{_topics.Prefix}/device/{tid}/channel/{channel}";
            _outbox.Enqueue(new MqttOutgoing(topic, MqttPayloads.Number(value), 0, true));
        }
        catch (Exception)
        {
            // a failing outbox must not break playback; the next value is sent as usual
        }
    }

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
                Leave(removed);
            }

            foreach (var added in current.Except(_observed).ToList())
            {
                Attach(added);
            }
        }
    }

    // A change of the device state: values of a device that left "connected" are zero; every change starts from a clean slate.
    private void OnDevicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not Device device || !_running)
        {
            return;
        }

        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(Device.DeviceState))
        {
            if (device.DeviceState != DeviceState.Connected)
            {
                _throttler.FlushZeros(MqttTopics.ToTopicId(device.Id));
            }

            DeviceOutputObservers.Forget(device);
            if (device.DeviceState == DeviceState.Connected)
            {
                PublishInitialZeros(device);
            }
        }
    }

    // A connected device reports 0 for every channel that has no value yet, so the entities never stay "unknown".
    // A value that was applied first wins (SendIfNew does nothing for a channel that already sent).
    private void PublishInitialZeros(Device device)
    {
        var tid = MqttTopics.ToTopicId(device.Id);
        for (var channel = 0; channel < device.NumberOfChannels; channel++)
        {
            _throttler.SendIfNew(tid, channel, 0f);
        }
    }

    // The device is gone: forget its values and clear the retained channel topics.
    private void Leave(Device device)
    {
        var tid = MqttTopics.ToTopicId(device.Id);
        _throttler.Remove(tid);
        DeviceOutputObservers.Forget(device);
        for (var channel = 0; channel < device.NumberOfChannels; channel++)
        {
            Enqueue(new MqttOutgoing($"{_topics.Prefix}/device/{tid}/channel/{channel}", string.Empty, 1, true));
        }
    }

    // Queues a message; a failing outbox must not break the device list handling.
    private void Enqueue(MqttOutgoing message)
    {
        try
        {
            _outbox.Enqueue(message);
        }
        catch (Exception)
        {
            // the next snapshot repeats the state; nothing to do here
        }
    }

    private void Attach(Device device)
    {
        device.PropertyChanged += OnDevicePropertyChanged;
        _observed.Add(device);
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
