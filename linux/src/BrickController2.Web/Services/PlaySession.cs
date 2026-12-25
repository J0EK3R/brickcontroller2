// PlaySession: the single global "play" session (one creation at a time), including the dead-man rule.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.BusinessLogic;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.PlatformServices.InputDevice;
using BrickController2.PlatformServices.InputDeviceService;
using Microsoft.Extensions.Logging;

namespace BrickController2.Web.Services;

/// <summary>
/// Life cycle of a play session.
/// </summary>
public enum PlayState
{
    /// <summary>
    /// Nothing is playing.
    /// </summary>
    Idle,

    /// <summary>
    /// Devices are being connected.
    /// </summary>
    Connecting,

    /// <summary>
    /// Input events drive the outputs.
    /// </summary>
    Playing,

    /// <summary>
    /// Outputs are being zeroed and devices disconnected.
    /// </summary>
    Stopping,
}

/// <summary>
/// Tunable timings of the session.
/// </summary>
public sealed class PlayOptions
{
    /// <summary>
    /// Interval of the watchdog that checks the owner circuit and the devices.
    /// </summary>
    public TimeSpan WatchdogInterval { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Time between zeroing the outputs and disconnecting, so the output loops of the devices can still send the zero
    /// (a disconnect alone does not guarantee that the last telegram was the stop).
    /// </summary>
    public TimeSpan OutputFlushDelay { get; set; } = TimeSpan.FromMilliseconds(150);

    /// <summary>
    /// Upper limit for connecting all devices.
    /// </summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(60);
}

/// <summary>
/// Snapshot of one device used by the session.
/// </summary>
/// <param name="Name">Device name.</param>
/// <param name="State">Connection state.</param>
/// <param name="Battery">Battery text, empty when unknown.</param>
public sealed record PlayDeviceStatus(string Name, DeviceState State, string Battery);

/// <summary>
/// Plays one creation profile with input from the browser. Only one session exists because devices are exclusive.
/// <para>
/// Dead-man rule: the session is owned by a browser circuit. When that circuit is gone for longer than the grace
/// period of the <see cref="ICircuitRegistry"/>, a device disconnects, or the host shuts down, all outputs are set to 0,
/// the devices are disconnected and the session ends. Errors never escape as exceptions; they become <see cref="Message"/>.
/// </para>
/// </summary>
public sealed class PlaySession : IAsyncDisposable
{
    private readonly IDeviceManager _deviceManager;
    private readonly Func<IPlayLogic> _playLogicFactory;
    private readonly IInputDeviceEventService _events;
    private readonly ICircuitRegistry _circuits;
    private readonly ManualConnectionService _manual;
    private readonly PlayOptions _options;
    private readonly ILogger<PlaySession> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, float> _liveValues = new();

    private volatile PlayState _state = PlayState.Idle;
    private volatile string _message = string.Empty;
    private IPlayLogic? _playLogic;
    private List<Device> _devices = new();
    private string _owner = string.Empty;
    private CancellationTokenSource? _watchdogCts;
    private volatile string? _lostDevice;

    /// <summary>
    /// Creates the session.
    /// </summary>
    public PlaySession(
        IDeviceManager deviceManager,
        Func<IPlayLogic> playLogicFactory,
        IInputDeviceEventService events,
        ICircuitRegistry circuits,
        ManualConnectionService manual,
        PlayOptions options,
        ILogger<PlaySession> logger)
    {
        _deviceManager = deviceManager;
        _playLogicFactory = playLogicFactory;
        _events = events;
        _circuits = circuits;
        _manual = manual;
        _options = options;
        _logger = logger;
    }

    /// <summary>
    /// Current state.
    /// </summary>
    public PlayState State => _state;

    /// <summary>
    /// Last message for the user (error or reason the session ended); empty when none. It is the English source text; pages
    /// show it with <c>L[Message, MessageArgs]</c> so every browser reads it in its own language.
    /// </summary>
    public string Message => _message;

    /// <summary>
    /// Arguments of the <see cref="Message"/> format string.
    /// </summary>
    public object[] MessageArgs { get; private set; } = [];

    /// <summary>
    /// Creation being played, or null.
    /// </summary>
    public Creation? Creation { get; private set; }

    /// <summary>
    /// Profile being played, or null.
    /// </summary>
    public ControllerProfile? Profile { get; private set; }

    /// <summary>
    /// Circuit id of the owner, empty when idle.
    /// </summary>
    public string Owner => _owner;

    /// <summary>
    /// Snapshot of the devices of the running session.
    /// </summary>
    public IReadOnlyList<PlayDeviceStatus> DeviceStatuses
        => _devices.Select(d => new PlayDeviceStatus(d.Name, d.DeviceState, d.BatteryVoltage is "-" ? string.Empty : d.BatteryVoltage + d.BatteryVoltageSign)).ToArray();

    /// <summary>
    /// Latest value of every input code seen during the session, keyed "Controller 1 Axis X".
    /// </summary>
    public IReadOnlyDictionary<string, float> LiveValues => _liveValues;

    /// <summary>
    /// Starts playing a profile of a creation.
    /// </summary>
    /// <param name="ownerCircuit">Circuit id of the browser that owns the session.</param>
    /// <param name="creation">Creation to play.</param>
    /// <param name="profile">Profile of the creation.</param>
    /// <returns>True when playing; otherwise <see cref="Message"/> tells why not.</returns>
    public async Task<bool> StartAsync(string ownerCircuit, Creation creation, ControllerProfile profile)
    {
        if (!await _gate.WaitAsync(0).ConfigureAwait(false))
        {
            SetMessage(UiText.Key("A play session is already starting or stopping."));
            return false;
        }

        try
        {
            if (_state != PlayState.Idle)
            {
                SetMessage(UiText.Key("Another session is already playing; stop it first."));
                return false;
            }

            SetMessage(string.Empty);
            return await StartCoreAsync(ownerCircuit, creation, profile).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Stops the session: zero all outputs, stop the play logic, disconnect the devices. Safe to call at any time.
    /// </summary>
    /// <param name="reason">Reason shown to the user (English source text, see <see cref="UiText.Key"/>); empty for a normal stop.</param>
    /// <param name="args">Arguments of the reason format string.</param>
    public async Task StopAsync(string reason = "", params object[] args)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_state == PlayState.Idle)
            {
                return;
            }

            await StopCoreAsync(reason, args).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Checks whether the device (and sequence/macro) referenced by an action still exists.
    /// </summary>
    /// <param name="action">Action to check.</param>
    public bool ValidateAction(ControllerAction action) => _playLogicFactory().ValidateControllerAction(action);

    /// <summary>
    /// Validates a creation without playing it.
    /// </summary>
    /// <param name="creation">Creation to check.</param>
    /// <returns>A message when the creation cannot be played, otherwise null.</returns>
    public string? ValidateCreation(Creation creation) => DescribeProblem(_playLogicFactory().ValidateCreation(creation));

    /// <summary>
    /// User readable text for a validation result; null for Ok.
    /// </summary>
    private static string? DescribeProblem(CreationValidationResult result) => result switch
    {
        CreationValidationResult.Ok => null,
        CreationValidationResult.MissingControllerAction => UiText.Key("The creation has no controller actions yet."),
        CreationValidationResult.MissingDevice => UiText.Key("A device used by the creation does not exist (any more)."),
        CreationValidationResult.MissingSequence => UiText.Key("A sequence used by the creation is missing."),
        _ => UiText.Key("A macro used by the creation is not available on its device."),
    };

    /// <inheritdoc />
    public async ValueTask DisposeAsync() => await StopAsync(UiText.Key("The host is shutting down.")).ConfigureAwait(false);

    /// <summary>
    /// Validates, connects and starts; on any failure everything that was opened is closed again.
    /// </summary>
    private async Task<bool> StartCoreAsync(string ownerCircuit, Creation creation, ControllerProfile profile)
    {
        var playLogic = _playLogicFactory();
        var problem = DescribeProblem(playLogic.ValidateCreation(creation));
        if (problem is not null)
        {
            SetMessage(problem);
            return false;
        }

        var devices = creation.GetDeviceIds().Select(_deviceManager.GetDeviceById).OfType<Device>().ToList();
        if (devices.Any(d => d.DeviceType is not DeviceType.Infrared) && !await _deviceManager.IsBluetoothOnAsync().ConfigureAwait(false))
        {
            SetMessage(UiText.Key("Bluetooth is off or no adapter was found."));
            return false;
        }

        _state = PlayState.Connecting;
        Creation = creation;
        Profile = profile;
        _owner = ownerCircuit;
        _devices = devices;
        _lostDevice = null;
        _liveValues.Clear();

        try
        {
            await _manual.DisconnectAllAsync().ConfigureAwait(false);

            using var cts = new CancellationTokenSource(_options.ConnectTimeout);
            // power sources (for example BuWizz) first, like the Android player does
            foreach (var device in devices.OrderByDescending(d => d.CanBePowerSource))
            {
                if (!await ConnectDeviceAsync(device, creation, cts.Token).ConfigureAwait(false))
                {
                    SetMessage(UiText.Key("Could not connect to {0}."), device.Name);
                    await CleanUpAsync().ConfigureAwait(false);
                    return false;
                }
            }

            playLogic.ActiveProfile = profile;
            _playLogic = playLogic;
            _events.InputDeviceEvent += OnInputEvent;
            playLogic.StartPlay();
            _state = PlayState.Playing;
            StartWatchdog();
            _logger.LogInformation("Playing {Creation} / {Profile} with {Count} device(s)", creation.Name, profile.Name, devices.Count);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Starting play failed");
            SetMessage(UiText.Key("Starting failed: {0}"), ex.Message);
            await CleanUpAsync().ConfigureAwait(false);
            return false;
        }
    }

    /// <summary>
    /// Connects one device with the channel configuration derived from the creation's actions.
    /// </summary>
    /// <returns>True when the device is connected.</returns>
    private async Task<bool> ConnectDeviceAsync(Device device, Creation creation, CancellationToken token)
    {
        var channels = creation.ControllerProfiles
            .SelectMany(p => p.ControllerEvents.SelectMany(e => e.ControllerActions))
            .Where(a => a.DeviceId == device.Id)
            .Select(a => new ChannelConfiguration
            {
                Channel = a.Channel,
                ChannelOutputType = a.ChannelOutputType,
                MaxServoAngle = a.MaxServoAngle,
                ServoBaseAngle = a.ServoBaseAngle,
                StepperAngle = a.StepperAngle,
            })
            .ToList();

        var result = await device.ConnectAsync(false, OnDeviceDisconnected, channels, true, false, token).ConfigureAwait(false);
        return result == DeviceConnectionResult.Ok;
    }

    /// <summary>
    /// Stop sequence of a running session (called under the gate).
    /// </summary>
    private async Task StopCoreAsync(string reason, object[] args)
    {
        _state = PlayState.Stopping;
        if (reason.Length > 0)
        {
            SetMessage(reason, args);
            _logger.LogWarning("Play stopped: {Reason}", string.Format(System.Globalization.CultureInfo.InvariantCulture, reason, args));
        }

        await CleanUpAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Zero outputs, stop logic, unsubscribe, disconnect, reset state. Never throws.
    /// </summary>
    private async Task CleanUpAsync()
    {
        try
        {
            _watchdogCts?.Cancel();
            ZeroAllOutputs();

            if (_playLogic is not null)
            {
                _events.InputDeviceEvent -= OnInputEvent;
                _playLogic.StopPlay();
                _playLogic = null;
            }

            // a second zero pass after the sequence/macro players stopped, then give the output loops time to send it
            ZeroAllOutputs();
            if (_devices.Count > 0)
            {
                await Task.Delay(_options.OutputFlushDelay).ConfigureAwait(false);
            }

            await Task.WhenAll(_devices.Select(DisconnectQuietlyAsync)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Cleaning up the play session failed");
        }
        finally
        {
            // the watchdog may be the caller (dead-man stop), so it is only cancelled, never awaited
            _watchdogCts?.Dispose();
            _watchdogCts = null;
            _devices = new List<Device>();
            Creation = null;
            Profile = null;
            _owner = string.Empty;
            _state = PlayState.Idle;
        }
    }

    /// <summary>
    /// Sets every channel of every device to 0.
    /// </summary>
    private void ZeroAllOutputs()
    {
        foreach (var device in _devices)
        {
            for (var channel = 0; channel < device.NumberOfChannels; channel++)
            {
                try
                {
                    device.SetOutput(channel, 0);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Zeroing channel {Channel} of {Device} failed", channel, device.Name);
                }
            }
        }
    }

    /// <summary>
    /// Disconnect that swallows errors.
    /// </summary>
    private async Task DisconnectQuietlyAsync(Device device)
    {
        try
        {
            await device.DisconnectAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Disconnecting {Device} failed", device.Name);
        }
    }

    /// <summary>
    /// Forwards an input event to the play logic and remembers the value for the live view.
    /// </summary>
    private void OnInputEvent(object? sender, InputDeviceEventArgs e)
    {
        foreach (var ((type, code), value) in e.InputDeviceEvents)
        {
            _liveValues[$"{e.InputDeviceId} {type} {code}"] = value;
        }

        try
        {
            _playLogic?.ProcessGameControllerEvent(e);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Processing an input event failed");
        }
    }

    /// <summary>
    /// A device lost its link while playing: remember it, the watchdog ends the session.
    /// </summary>
    private void OnDeviceDisconnected(Device device)
    {
        if (_state == PlayState.Playing)
        {
            _lostDevice = device.Name;
        }
    }

    /// <summary>
    /// Starts the watchdog loop for the dead-man rule.
    /// </summary>
    private void StartWatchdog()
    {
        _watchdogCts = new CancellationTokenSource();
        var token = _watchdogCts.Token;
        _ = Task.Run(() => WatchdogAsync(token));
    }

    /// <summary>
    /// Ends the session when the owner circuit is gone or a device was lost.
    /// </summary>
    private async Task WatchdogAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(_options.WatchdogInterval, token).ConfigureAwait(false);

                string? reason = null;
                object[] args = [];
                if (!_circuits.IsAlive(_owner))
                {
                    reason = UiText.Key("The browser went away; play stopped for safety.");
                }
                else if (_lostDevice is { } lost)
                {
                    reason = UiText.Key("{0} disconnected; play stopped.");
                    args = [lost];
                }

                if (reason is not null)
                {
                    await StopAsync(reason, args).ConfigureAwait(false);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// Stores the message together with its format arguments (the arguments first: readers check the message).
    /// </summary>
    private void SetMessage(string message, params object[] args)
    {
        MessageArgs = args;
        _message = message;
    }
}
