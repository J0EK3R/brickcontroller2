// WebInputDeviceService: the core input device service that exposes browser sessions as controllers.
using System;
using System.Collections.Generic;
using System.Linq;
using BrickController2.InputDeviceManagement;
using BrickController2.PlatformServices.InputDevice;
using BrickController2.PlatformServices.InputDeviceService;
using Microsoft.Extensions.Logging;

namespace BrickController2.Linux.Input;

/// <summary>
/// Keeps the list of browser sources ("attachments") and mirrors it as <see cref="WebInputDevice"/> instances in the core
/// input device manager. The manager initialises the services when the first listener subscribes (play starts) and stops
/// them when the last one leaves, so the devices only exist while somebody plays.
/// </summary>
public sealed class WebInputDeviceService : InputDeviceServiceBase<WebInputDevice>
{
    private readonly Dictionary<string, string> _attachments = new(); // source id -> display name (insertion order = number order)
    private readonly List<string> _order = new();
    private bool _initialized;

    /// <summary>
    /// Creates the service and registers it with the manager.
    /// </summary>
    public WebInputDeviceService(IInputDeviceManagerService inputDeviceManagerService, ILogger<WebInputDeviceService> logger)
        : base(inputDeviceManagerService, logger)
    {
    }

    /// <summary>
    /// Registers a browser source; its device appears immediately when play is active, otherwise at the next start.
    /// </summary>
    /// <param name="sourceId">Unique source (circuit) id.</param>
    /// <param name="displayName">Browser name for the device list.</param>
    public void Attach(string sourceId, string displayName)
    {
        lock (_lockObject)
        {
            if (!_attachments.TryAdd(sourceId, displayName))
            {
                return;
            }

            _order.Add(sourceId);
            if (_initialized)
            {
                CreateDevice(sourceId);
            }
        }
    }

    /// <summary>
    /// Removes a browser source and its device (which releases every held button and axis).
    /// </summary>
    /// <param name="sourceId">Source id given to <see cref="Attach"/>.</param>
    public void Detach(string sourceId)
    {
        lock (_lockObject)
        {
            if (_attachments.Remove(sourceId))
            {
                _order.Remove(sourceId);
                TryRemoveInputDevice(d => d.SourceId == sourceId, out _);
            }
        }
    }

    /// <summary>
    /// True when the source currently has a device (play is active and the source is attached).
    /// </summary>
    public bool HasDevice(string sourceId) => TryGetInputDevice(d => d.SourceId == sourceId, out _);

    /// <summary>
    /// Forwards input of a source to its device; ignored when there is no device (no play session).
    /// </summary>
    /// <param name="sourceId">Source id.</param>
    /// <param name="values">Event values.</param>
    /// <returns>True when a device received the values.</returns>
    public bool Submit(string sourceId, IReadOnlyDictionary<(InputDeviceEventType, string), float> values)
    {
        if (!TryGetInputDevice(d => d.SourceId == sourceId, out var device))
        {
            return false;
        }

        device.Submit(values);
        return true;
    }

    /// <summary>
    /// Called by the manager when play starts: creates a device for every attached source.
    /// </summary>
    public override void Initialize()
    {
        lock (_lockObject)
        {
            _initialized = true;
            foreach (var sourceId in _order.ToArray())
            {
                CreateDevice(sourceId);
            }
        }
    }

    /// <summary>
    /// Called by the manager when play ends; the manager itself stops and removes the devices.
    /// </summary>
    public override void Stop()
    {
        lock (_lockObject)
        {
            _initialized = false;
        }
    }

    /// <summary>
    /// Adds the device of one source to the manager.
    /// </summary>
    private void CreateDevice(string sourceId)
    {
        var number = GetFirstUnusedInputDeviceNumber();
        AddInputDevice(new WebInputDevice(InputDeviceEventService, number, $"Web gamepad {_attachments[sourceId]}", sourceId));
        _logger.LogInformation("Web input device Controller {Number} created for {Source}", number, sourceId);
    }
}
