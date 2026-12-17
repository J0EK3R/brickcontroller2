// Input device service of the MQTT controller: lets the input device manager create and remove the "MQTT 1" device.
using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using BrickController2.InputDeviceManagement;
using BrickController2.PlatformServices.InputDeviceService;
using Microsoft.Extensions.Logging;

namespace BrickController2.Mqtt.Control;

/// <summary>
/// Registers itself with the <see cref="IInputDeviceManagerService"/>, which calls <see cref="Initialize"/> when the first
/// listener appears (Play page, mapping dialog, tester page) and <see cref="Stop"/> when the last one leaves. The device
/// exists only while control is active (see <see cref="IMqttControlGate"/>).
/// Lock note: the manager calls <see cref="Initialize"/> and <see cref="Stop"/> under its own lock, so this class takes no lock
/// of its own around manager calls (a lock order inversion would deadlock); it uses an atomic flag instead.
/// </summary>
public sealed class MqttInputDeviceService : InputDeviceServiceBase<MqttInputDevice>
{
    private readonly IInputDeviceManagerService _manager;
    private readonly IMqttControlGate _gate;

    // 1 while the device is added to the manager (the flag, not a lookup, makes "add once" atomic)
    private int _deviceAdded;

    /// <summary>
    /// Creates the service and registers it with the manager.
    /// </summary>
    /// <param name="manager">The input device manager.</param>
    /// <param name="gate">Tells whether control is active.</param>
    /// <param name="logger">Logger of the base class.</param>
    public MqttInputDeviceService(IInputDeviceManagerService manager, IMqttControlGate gate, ILogger<MqttInputDeviceService> logger)
        : base(manager, logger)
    {
        _manager = manager;
        _gate = gate;
    }

    /// <summary>
    /// Raised through the feature: the device was removed by the manager (see <see cref="MqttControlEndpoint.Stopped"/>).
    /// Set once by the feature before the service is used.
    /// </summary>
    public Action DeviceRemoved { get; set; } = () => { };

    /// <inheritdoc />
    public override void Initialize()
    {
        // first listener appeared (manager lock held)
        if (_gate.IsActive)
        {
            EnsureDevice();
        }
    }

    /// <inheritdoc />
    public override void Stop()
    {
        // last listener left, or the feature ended its session (device removal raises the releases)
        while (TryRemoveInputDevice(out _))
        {
            // removed
        }

        Volatile.Write(ref _deviceAdded, 0);
    }

    /// <summary>
    /// Control became active: adds the device when someone already listens (the Play page is open). Otherwise the manager
    /// calls <see cref="Initialize"/> later.
    /// </summary>
    public void Attach()
    {
        if (CanProcessEvents)
        {
            EnsureDevice();
        }
    }

    /// <summary>
    /// Control ended: removes the device (its stop raises the releases).
    /// </summary>
    public void Detach() => Stop();

    /// <summary>
    /// Gets the device when it exists.
    /// </summary>
    /// <param name="device">The device.</param>
    public bool TryGetDevice([MaybeNullWhen(false)] out MqttInputDevice device) => TryGetInputDevice(_ => true, out device);

    /// <summary>
    /// Releases every input of the device (neutral events), the device stays registered. No-op without a device.
    /// </summary>
    public void ReleaseAll()
    {
        if (TryGetDevice(out var device))
        {
            device.ReleaseAll();
        }
    }

    // Adds the device exactly once, even when the manager and the feature call at the same time.
    private void EnsureDevice()
    {
        if (Interlocked.CompareExchange(ref _deviceAdded, 1, 0) == 0)
        {
            AddInputDevice(new MqttInputDevice(_manager, new MqttControlEndpoint(() => DeviceRemoved())));
        }
    }
}
