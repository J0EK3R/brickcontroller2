// Writes device list changes and state changes into the trace buffer.
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using BrickController2.DeviceManagement;
using Microsoft.Extensions.Logging;

namespace BrickController2.McpServer.Diagnostics;

/// <summary>
/// Observes <see cref="IDeviceManager.Devices"/> and each <see cref="Device"/> and traces added/removed devices
/// and changes of state, name, battery and firmware. Start/Stop are idempotent.
/// </summary>
public sealed class DeviceEventsObserver : IDisposable
{
    // Device properties worth tracing (the others, e.g. output level, change too often or carry no diagnostics value).
    private static readonly HashSet<string> TracedProperties =
        [nameof(Device.DeviceState), nameof(Device.Name), nameof(Device.BatteryVoltage), nameof(Device.FirmwareVersion), nameof(Device.HardwareVersion)];

    private readonly IDeviceManager _deviceManager;
    private readonly TraceBuffer _trace;
    private readonly object _lock = new();
    private readonly List<Device> _observed = [];
    private bool _running;

    /// <summary>
    /// Creates the observer.
    /// </summary>
    /// <param name="deviceManager">The device manager to observe.</param>
    /// <param name="trace">Target buffer.</param>
    public DeviceEventsObserver(IDeviceManager deviceManager, TraceBuffer trace)
    {
        _deviceManager = deviceManager;
        _trace = trace;
    }

    /// <summary>
    /// Starts observing (also attaches to the devices that exist already).
    /// </summary>
    public void Start()
    {
        lock (_lock)
        {
            if (_running)
            {
                return;
            }

            _running = true;
            _deviceManager.Devices.CollectionChanged += OnDevicesChanged;
            foreach (var device in _deviceManager.Devices)
            {
                Attach(device);
            }
        }
    }

    /// <summary>
    /// Stops observing.
    /// </summary>
    public void Stop()
    {
        lock (_lock)
        {
            if (!_running)
            {
                return;
            }

            _running = false;
            _deviceManager.Devices.CollectionChanged -= OnDevicesChanged;
            foreach (var device in _observed)
            {
                device.PropertyChanged -= OnDevicePropertyChanged;
            }

            _observed.Clear();
        }
    }

    /// <inheritdoc />
    public void Dispose() => Stop();

    private void OnDevicesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        lock (_lock)
        {
            if (!_running)
            {
                return;
            }

            if (e.Action == NotifyCollectionChangedAction.Reset)
            {
                // Reset does not tell which devices went away: re-attach to the current list.
                foreach (var old in _observed)
                {
                    old.PropertyChanged -= OnDevicePropertyChanged;
                }

                _observed.Clear();
                foreach (var device in _deviceManager.Devices)
                {
                    Attach(device);
                }

                _trace.Add(LogLevel.Information, "device", $"device list reset ({_observed.Count} devices)");
                return;
            }

            foreach (Device device in e.NewItems ?? Array.Empty<Device>())
            {
                Attach(device);
                _trace.Add(LogLevel.Information, "device", $"added {Describe(device)}");
            }

            foreach (Device device in e.OldItems ?? Array.Empty<Device>())
            {
                device.PropertyChanged -= OnDevicePropertyChanged;
                _observed.Remove(device);
                _trace.Add(LogLevel.Information, "device", $"removed {Describe(device)}");
            }
        }
    }

    private void Attach(Device device)
    {
        device.PropertyChanged += OnDevicePropertyChanged;
        _observed.Add(device);
    }

    private void OnDevicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is Device device && e.PropertyName is not null && TracedProperties.Contains(e.PropertyName))
        {
            var value = e.PropertyName switch
            {
                nameof(Device.DeviceState) => device.DeviceState.ToString(),
                nameof(Device.Name) => device.Name,
                nameof(Device.BatteryVoltage) => device.BatteryVoltage,
                nameof(Device.FirmwareVersion) => device.FirmwareVersion,
                _ => device.HardwareVersion,
            };
            _trace.Add(LogLevel.Information, "device", $"{Describe(device)}: {e.PropertyName} = {value}");
        }
    }

    private static string Describe(Device device) => $"{device.Name} [{device.Id}]";
}
