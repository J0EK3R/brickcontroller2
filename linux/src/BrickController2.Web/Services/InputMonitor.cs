// InputMonitor: read-only recorder of every input device event, shown on the Input page.
using System;
using System.Collections.Generic;
using System.Linq;
using BrickController2.InputDeviceManagement;
using BrickController2.PlatformServices.InputDevice;

namespace BrickController2.Web.Services;

/// <summary>
/// One recorded input event.
/// </summary>
/// <param name="Seq">Running number, unique and increasing; survives <see cref="InputMonitor.Clear"/>.</param>
/// <param name="Time">Local time the event arrived.</param>
/// <param name="ControllerId">Controller id such as "Controller 1".</param>
/// <param name="Type">Button or axis.</param>
/// <param name="Code">Event code such as "ButtonA" or "X".</param>
/// <param name="Value">Value (buttons 0 or 1, axes -1 to 1).</param>
public sealed record InputLogEntry(long Seq, DateTime Time, string ControllerId, InputDeviceEventType Type, string Code, float Value);

/// <summary>
/// Latest state of one controller.
/// </summary>
/// <param name="Id">Controller id such as "Controller 1".</param>
/// <param name="Name">Display name of the device, or the id when the device was not announced.</param>
/// <param name="Values">Latest value per event, only for events seen so far.</param>
public sealed record InputControllerState(string Id, string Name, IReadOnlyDictionary<(InputDeviceEventType Type, string Code), float> Values);

/// <summary>
/// Listens to the same event stream the play logic receives and keeps the live state of every controller plus a ring buffer
/// of the latest events. It never writes to the input devices or to any output. Because the core manager only creates the
/// input devices while somebody listens, the monitor subscribes lazily: <see cref="Acquire"/> when an Input page opens,
/// <see cref="Release"/> when it closes; the last release unsubscribes again.
/// </summary>
public sealed class InputMonitor
{
    /// <summary>
    /// Number of events kept in the log.
    /// </summary>
    public const int Capacity = 1000;

    private readonly IInputDeviceManagerService _manager;
    private readonly TimeProvider _time;
    private readonly object _lock = new();
    private readonly Queue<InputLogEntry> _log = new();
    private readonly Dictionary<string, string> _names = new();
    private readonly Dictionary<string, Dictionary<(InputDeviceEventType, string), float>> _values = new();
    private int _users;
    private long _seq;

    /// <summary>
    /// Creates the monitor.
    /// </summary>
    /// <param name="manager">Core input device manager (event source and device list).</param>
    /// <param name="time">Clock; defaults to the system clock.</param>
    public InputMonitor(IInputDeviceManagerService manager, TimeProvider? time = null)
    {
        _manager = manager;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Number of Input pages that currently use the monitor.
    /// </summary>
    public int Users
    {
        get
        {
            lock (_lock)
            {
                return _users;
            }
        }
    }

    /// <summary>
    /// Registers a page; the first one subscribes to the event streams.
    /// </summary>
    public void Acquire()
    {
        bool first;
        lock (_lock)
        {
            first = _users++ == 0;
        }

        if (first)
        {
            // the change event first, so the devices that the first listener makes appear are announced to us
            _manager.InputDevicesChangedEvent += OnDevicesChanged;
            _manager.InputDeviceEvent += OnEvent;
            foreach (var device in _manager.GetInputDevices())
            {
                lock (_lock)
                {
                    _names[device.InputDeviceId] = device.Name;
                }
            }
        }
    }

    /// <summary>
    /// Unregisters a page; the last one unsubscribes and forgets the live state (the log stays until cleared).
    /// </summary>
    public void Release()
    {
        bool last;
        lock (_lock)
        {
            last = _users > 0 && --_users == 0;
        }

        if (last)
        {
            _manager.InputDeviceEvent -= OnEvent;
            _manager.InputDevicesChangedEvent -= OnDevicesChanged;
            lock (_lock)
            {
                _names.Clear();
                _values.Clear();
            }
        }
    }

    /// <summary>
    /// Records the events of one controller; public so tests and other sources can feed the monitor directly.
    /// </summary>
    public void OnEvent(object? sender, InputDeviceEventArgs args)
    {
        var now = _time.GetLocalNow().DateTime;
        lock (_lock)
        {
            if (!_values.TryGetValue(args.InputDeviceId, out var values))
            {
                _values[args.InputDeviceId] = values = new();
            }

            foreach (var ((type, code), value) in args.InputDeviceEvents)
            {
                values[(type, code)] = value;
                _log.Enqueue(new InputLogEntry(++_seq, now, args.InputDeviceId, type, code, value));
            }

            while (_log.Count > Capacity)
            {
                _log.Dequeue();
            }
        }
    }

    /// <summary>
    /// Keeps the names of connected controllers and drops the state of disconnected ones.
    /// </summary>
    public void OnDevicesChanged(object? sender, InputDeviceChangedEventArgs args)
    {
        lock (_lock)
        {
            foreach (var device in args.Items)
            {
                if (args.Action == NotifyInputDevicesChangedAction.Connected)
                {
                    _names[device.InputDeviceId] = device.Name;
                    _values.TryAdd(device.InputDeviceId, new());
                }
                else
                {
                    _names.Remove(device.InputDeviceId);
                    _values.Remove(device.InputDeviceId);
                }
            }
        }
    }

    /// <summary>
    /// Live state of every known controller, ordered by id (natural: Controller 2 before Controller 10).
    /// </summary>
    public IReadOnlyList<InputControllerState> Controllers()
    {
        lock (_lock)
        {
            return _values.Keys.Concat(_names.Keys).Distinct()
                .OrderBy(id => id.Length).ThenBy(id => id, StringComparer.Ordinal)
                .Select(id => new InputControllerState(
                    id,
                    _names.GetValueOrDefault(id, id),
                    _values.TryGetValue(id, out var v) ? new Dictionary<(InputDeviceEventType, string), float>(v) : new()))
                .ToArray();
        }
    }

    /// <summary>
    /// Copy of the log, oldest first.
    /// </summary>
    public IReadOnlyList<InputLogEntry> Log()
    {
        lock (_lock)
        {
            return _log.ToArray();
        }
    }

    /// <summary>
    /// Empties the log (the live state stays).
    /// </summary>
    public void Clear()
    {
        lock (_lock)
        {
            _log.Clear();
        }
    }

    /// <summary>
    /// Formats log entries as tab separated text for the export: time, controller, type, code, value.
    /// </summary>
    public static string Export(IEnumerable<InputLogEntry> entries)
        => string.Join("\n", entries.Select(e => string.Join('\t',
            e.Time.ToString("yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture),
            e.ControllerId, e.Type, e.Code,
            e.Value.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)))) + "\n";
}
