// The single fail-safe action of the control source: stop everything, as far as the app can.
using System;
using BrickController2.BusinessLogic;
using BrickController2.DeviceManagement;
using Microsoft.Extensions.Logging;

namespace BrickController2.Mqtt.Control;

/// <summary>
/// Stops all outputs. Every step is best effort in its own try/catch, <see cref="Run"/> never throws.
/// Order: (1) write zero to all connected devices directly on the calling thread, so the stop works even when the UI thread
/// is blocked; (2) on the UI thread release the MQTT controller, stop sequences/toggle macros and reset the latched state of
/// the running playbacks (<see cref="ActivePlayLogics"/>), then write zero once more (catches a sequence tick in between).
/// This is not a safety function (no emergency stop): see the README.
/// </summary>
public sealed class MqttStopAllAction
{
    private readonly IDeviceManager _devices;
    private readonly MqttInputDeviceService _service;
    private readonly Action<Action> _dispatch;
    private readonly ILogger _logger;

    /// <summary>
    /// Creates the stop action.
    /// </summary>
    /// <param name="devices">All known devices.</param>
    /// <param name="service">The input device service that owns the MQTT controller.</param>
    /// <param name="dispatch">Runs an action on the UI thread.</param>
    /// <param name="loggerFactory">Source of the logger (category <see cref="MqttControlOptions.LogCategory"/>).</param>
    public MqttStopAllAction(IDeviceManager devices, MqttInputDeviceService service, Action<Action> dispatch, ILoggerFactory loggerFactory)
    {
        _devices = devices;
        _service = service;
        _dispatch = dispatch;
        _logger = loggerFactory.CreateLogger(MqttControlOptions.LogCategory);
    }

    /// <summary>
    /// What stops the running playbacks on the UI thread; the core registry by default. Tests replace it so that a stop does not
    /// reach playbacks of other tests running at the same time (the registry is static).
    /// </summary>
    internal Action StopPlaybacks { get; set; } = ActivePlayLogics.StopAllOutputs;

    /// <summary>
    /// Stops everything.
    /// </summary>
    /// <param name="reason">Why (logged as a warning, so a client sees it on the log topic). Must not contain untrusted text.</param>
    public void Run(string reason)
    {
        Guard(ZeroConnectedDevices);
        Guard(() => _dispatch(OnUiThread));
        _logger.LogWarning("MQTT control stopped all outputs: {Reason}", reason);
    }

    // The part that needs the UI thread: the playback state is not thread-safe and events go to the Play page there.
    // The core hook writes zero with SetOutput (it must not depend on the output observer), so output observers (MQTT
    // channel values and other output observers) do not see its zeros. The ApplyOutput zeroing before and after it makes them see
    // 0, and the last one also catches a sequence tick in between. Observers report changes only: they now hold 0 as last value, so the next
    // non-zero value is reported again.
    private void OnUiThread()
    {
        Guard(_service.ReleaseAll);
        Guard(StopPlaybacks);
        Guard(ZeroConnectedDevices);
    }

    // Writes zero to every channel of every connected device; a failing device or channel does not stop the rest.
    private void ZeroConnectedDevices()
    {
        foreach (var device in Snapshot())
        {
            if (device.DeviceState != DeviceState.Connected || !device.HasOutputChannel)
            {
                continue;
            }

            for (var channel = 0; channel < device.NumberOfChannels; channel++)
            {
                Guard(() => device.ApplyOutput(channel, 0f));
            }
        }
    }

    // The collection is observable and changes on the UI thread: copy it first (retry once when it changes during the copy).
    private Device[] Snapshot()
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                return [.. _devices.Devices];
            }
            catch (InvalidOperationException)
            {
                // collection changed while copying
            }
        }

        return [];
    }

    private void Guard(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            // best effort; the exception text is a code-defined message, never an input of the publisher
            _logger.LogWarning("MQTT control stop step failed: {Message}", ex.Message);
        }
    }
}
