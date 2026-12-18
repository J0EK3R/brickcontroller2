using BrickController2.CreationManagement;
using BrickController2.DeviceManagement.IO;
using BrickController2.DeviceManagement.Lego;
using BrickController2.Helpers;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.Protocols;
using BrickController2.Settings;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using static BrickController2.CreationManagement.ControllerDefaults;

namespace BrickController2.DeviceManagement.MouldKing;

/// <summary>
/// MouldKing H4 (MKH4.0 module, e.g. from the 2D plotter set).
/// Protocol: ASCII messages 'T' + payload length (2 hex digits) + command (1 hex digit) + payload + 'W',
/// written to characteristic AE3B, answers/notifications are received on characteristic AE3C.
/// A channel is either a normal motor (speed control with T144) or a servo (position control with T303,
/// requires a motor with encoder).
///
/// Position reference of servo channels:
/// The position counter of the module is volatile. After a power cycle of the module it starts at 0 again,
/// wherever the shaft is (verified by test: the same target moves the motor again after a power cycle).
/// So the zero of the counter is the shaft position when the module was switched on (or the position where
/// the counter was reset the last time with T028XX). The center of a servo channel is this zero plus the
/// configured base angle. To get a fixed mechanical center, turn the shaft into that position
/// before switching on the module (or calibrate with "center here" after each power cycle).
/// The counter is never reset by this class: T028XX makes the first move after it land about 0x4000 units
/// off (firmware behaviour), so "center here" is done in software by changing the base angle instead.
/// </summary>
internal class MKH4 : BluetoothDevice
{
    /// <summary>
    /// Number of motor ports (A, B, C, D) of the MKH4.0 module. All per-channel buffers and masks use it.
    /// </summary>
    internal const int CHANNEL_COUNT = 4;

    /// <summary>
    /// Interval of the keep-alive request (T00CW) while connected. The keep-alive is sent by its own loop
    /// (<see cref="RunKeepAliveAsync"/>), so it runs with and without output processing.
    /// </summary>
    private static readonly TimeSpan HEARTBEAT_INTERVAL = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Max time to send changed settings to a connected module.
    /// </summary>
    private static readonly TimeSpan SETTINGS_WRITE_TIMEOUT = TimeSpan.FromSeconds(2);

    /// <summary>
    /// delay between two iterations of the output loop
    /// </summary>
    private static readonly TimeSpan SEND_DELAY = TimeSpan.FromMilliseconds(10);

    /// <summary>
    /// If nothing was sent for this time period, the last values are sent again as a safety net
    /// (e.g. if a "stop" message got lost, the module would keep the old speed values otherwise).
    /// </summary>
    private static readonly TimeSpan RESEND_DELAY = TimeSpan.FromMilliseconds(1000);

    /// <summary>
    /// max number of characters per BLE write (default ATT MTU of 23 minus 3 bytes header).
    /// Longer messages are split into several packets, the module reassembles them up to the closing 'W'.
    /// A larger MTU would allow a single write, but there is no MTU API in the BLE abstraction.
    /// </summary>
    private const int MAX_PACKET_LENGTH = 20;

    /// <summary>
    /// How often a request is (re)sent before it is given up. The module answers a request with the matching
    /// response, so the request is repeated until that response arrives.
    /// </summary>
    private const int REQUEST_MAX_ATTEMPTS = 8;

    /// <summary>
    /// Wait time between two attempts of a request (100 ms). The module needs about 42-60 ms to answer, so a
    /// shorter delay would send every request twice. Together with <see cref="REQUEST_MAX_ATTEMPTS"/>
    /// this gives a total timeout of about 8 x 100 ms = 800 ms per request.
    /// </summary>
    private static readonly TimeSpan REQUEST_RETRY_DELAY = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// How often the very first request (T041AABBW) is sent before the module counts as not answering:
    /// 20 x 100 ms = 2 s. The answer to it (T01711W) is the proof that the module is alive and listening.
    /// </summary>
    private const int FIRST_ANSWER_MAX_ATTEMPTS = 20;

    /// <summary>
    /// Max number of connection attempts of one ConnectAsync call (first try plus retries). A retry is only made
    /// after the link was lost during the connect setup.
    /// </summary>
    private const int CONNECT_MAX_ATTEMPTS = 3;

    /// <summary>
    /// Pause between a lost attempt and the next one. Gives the platform time to release the old connection.
    /// </summary>
    private static readonly TimeSpan CONNECT_RETRY_PAUSE = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// No further attempt is started when this much time has passed since the first one began.
    /// </summary>
    private static readonly TimeSpan CONNECT_RETRY_START_LIMIT = TimeSpan.FromSeconds(12);

    /// <summary>
    /// A retry is cut off when the whole connect call has taken this long. Together with the start limit this keeps
    /// the call within about 20 s (MCP connect_device gives up after at most 25 s).
    /// </summary>
    private static readonly TimeSpan CONNECT_TOTAL_LIMIT = TimeSpan.FromSeconds(18);

    /// <summary>
    /// Largest base angle in degrees (the calibration slider value -1..1 is scaled with it).
    /// </summary>
    private const int MAX_BASE_ANGLE = 180;

    /// <summary>
    /// Max time to wait for the "position reached" message (T027300W) during calibration.
    /// </summary>
    private static readonly TimeSpan POSITION_REACHED_TIMEOUT = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Max time to wait for the "position reached" message when moving to the base angle after connecting.
    /// </summary>
    private static readonly TimeSpan CONNECT_POSITION_TIMEOUT = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Every notification is acknowledged with a single 0x01 byte.
    /// </summary>
    private static readonly byte[] AckByte = { 0x01 };

    /// <summary>
    /// Service UUID the module advertises, used to detect it while scanning.
    /// </summary>
    internal static readonly Guid MOULD_KING_HUB_SCAN_SERVICE_UUID = BluetoothLowEnergy.GetGuid(0xaf30);

    // service AE3A: the actual control service
    private static readonly Guid MOULD_KING_HUB_SERVICE_AE3A_UUID = BluetoothLowEnergy.GetGuid(0xae3a);
    private static readonly Guid MOULD_KING_HUB_WRITE_NO_RESPONSE_AE3B_UUID = BluetoothLowEnergy.GetGuid(0xae3b);
    private static readonly Guid MOULD_KING_HUB_NOTIFY_AE3C_UUID = BluetoothLowEnergy.GetGuid(0xae3c);

    /// <summary>
    /// Current device settings. The snapshot is replaced as a whole when the settings change, so the output loop
    /// and the notification thread never read half-updated settings.
    /// </summary>
    private volatile MKH4Config _config;

    /// <summary>
    /// Channel flags of the last speed message that was sent. A change of the flags forces one resend
    /// of the last speed values. Only used by the output loop.
    /// </summary>
    private ImmutableArray<char> _lastSentFlags;

    /// <summary>
    /// Configuration (output type, base angle, max angle, ...) of each channel.
    /// Filled in ConnectAsync the same way as WirelessProtocolBasedDevice does it,
    /// because the base class BluetoothDevice does not pass the configurations on.
    /// </summary>
    private readonly StateStore<int, ChannelConfig> _channelConfigs = new();

    /// <summary>
    /// Buffers the requested speed values of all normal motor channels (range -0x7FFF..0x7FFF).
    /// It detects changes, repeats failed transmissions and remembers what was already applied.
    /// </summary>
    private readonly OutputValuesGroup<int> _outputValues;

    /// <summary>
    /// Buffers the requested target positions (absolute encoder positions) of all servo channels.
    /// </summary>
    private readonly OutputValuesGroup<int> _servoTargets;

    /// <summary>
    /// Position (in counter units) of the center of each servo channel, relative to the current zero of the
    /// volatile module counter (= base angle of the channel configuration converted to position units).
    /// </summary>
    private readonly int[] _centerPositions;

    /// <summary>
    /// The last requested target position (counter units) of each servo channel, i.e. where the last base angle
    /// move or servo command put the shaft. "Center here" turns it into the new center. Only meaningful while
    /// the channel is ready. Written by the output thread and the calibration, read by the calibration.
    /// </summary>
    private readonly int[] _currentTargets;

    /// <summary>
    /// True if the center position of a servo channel is known, so that targets can be calculated.
    /// Until then SetOutput is ignored for the channel, otherwise the motor could run to a wrong position.
    /// </summary>
    private readonly bool[] _servoReady;
    private readonly object _servoLock = new object();

    /// <summary>
    /// Serializes all writes to AE3B, because the ACK bytes are written from the notification callback
    /// while the output loop and the requests write at the same time.
    /// </summary>
    private readonly SemaphoreSlim _writeLock = new SemaphoreSlim(1, 1);

    // notifications can be split into several packets, so they are collected until the closing 'W'
    private readonly StringBuilder _notificationBuffer = new StringBuilder();
    private readonly object _notificationLock = new object();

    // pending requests and last received responses, both keyed by the response command (e.g. "7E")
    private readonly Dictionary<string, TaskCompletionSource<string>> _pendingRequests = new();
    private readonly Dictionary<string, string> _lastResponses = new();
    private readonly object _responseLock = new object();

    private IGattCharacteristic? _characteristic_AE3B_Write_No_Response;
    private IGattCharacteristic? _characteristic_AE3C_Notify;

    /// <summary>
    /// Follows the connection attempts and the callbacks of the platform, see <see cref="MKH4ConnectAttempt"/>.
    /// </summary>
    private readonly MKH4LinkGuard _linkGuard;

    /// <summary>
    /// Time source of all waiting during connect and requests (replaced by a manual one in tests).
    /// </summary>
    private readonly TimeProvider _time;

    /// <summary>
    /// Allows one running <see cref="ConnectAsync"/> call at a time (the whole retry loop, pauses included).
    /// </summary>
    private readonly SemaphoreSlim _connectGate = new(1, 1);

    /// <summary>
    /// Guards <see cref="_keepAliveCts"/> and <see cref="_keepAliveTask"/> (start and stop run on different threads).
    /// </summary>
    private readonly object _keepAliveLock = new();

    /// <summary>
    /// Cancels the running keep-alive loop, null while no loop runs.
    /// </summary>
    private CancellationTokenSource? _keepAliveCts;

    /// <summary>
    /// The running keep-alive loop, null while no loop runs.
    /// </summary>
    private Task? _keepAliveTask;

    public MKH4(string name, string address, IEnumerable<NamedSetting> settings, IDeviceRepository deviceRepository, IBluetoothLEService bleService)
        : this(name, address, settings, deviceRepository, bleService, TimeProvider.System, new MKH4LinkGuard())
    {
    }

    /// <summary>
    /// Constructor for tests with their own time source.
    /// </summary>
    internal MKH4(string name, string address, IEnumerable<NamedSetting> settings, IDeviceRepository deviceRepository, IBluetoothLEService bleService, TimeProvider time)
        : this(name, address, settings, deviceRepository, bleService, time, new MKH4LinkGuard())
    {
    }

    /// <summary>
    /// The BLE service is wrapped, so that the platform callbacks pass the connection attempt first.
    /// </summary>
    private MKH4(string name, string address, IEnumerable<NamedSetting> settings, IDeviceRepository deviceRepository, IBluetoothLEService bleService, TimeProvider time, MKH4LinkGuard linkGuard)
        : base(name, address, deviceRepository, new MKH4GuardedBleService(bleService, linkGuard))
    {
        _linkGuard = linkGuard;
        _time = time;

        // register the device settings (stored values are taken over) and take the first settings snapshot
        RegisterSettings(settings);
        _config = MKH4Config.FromSettings(CurrentSettings);
        _lastSentFlags = _config.ChannelFlags;

        // size all per-channel buffers
        _outputValues = new OutputValuesGroup<int>(CHANNEL_COUNT);
        _servoTargets = new OutputValuesGroup<int>(CHANNEL_COUNT);
        _centerPositions = new int[CHANNEL_COUNT];
        _currentTargets = new int[CHANNEL_COUNT];
        _servoReady = new bool[CHANNEL_COUNT];

        // default configuration (normal motors) until a connection delivers the real channel configuration,
        // ChannelConfiguration is a value type, so "default" is used for "no configuration"
        for (int channel = 0; channel < CHANNEL_COUNT; channel++)
        {
            _channelConfigs.Set(channel, ChannelConfig.From(default));
        }
    }

    /// <summary>
    /// Registers all device settings with their defaults. Values are bool, <see cref="Percent"/> or
    /// the <see cref="MKH4MotorType"/> enum (the settings page lists the enum member names). The names are also the keys
    /// of the translations (the limits of channels beyond D need additional translations).
    /// </summary>
    private void RegisterSettings(IEnumerable<NamedSetting> settings)
    {
        SetSettingValue(MKH4Config.StallProtectionName, settings, MKH4Config.DefaultStallProtection);
        SetSettingValue<Percent>(MKH4Config.MoveSpeedName, settings, MKH4Config.DefaultMoveSpeedPercent);

        SetSettingValue(MKH4Config.MotorStrengthEnabledName, settings, MKH4Config.MotorStrengthGroupName, MKH4Config.DefaultMotorStrengthEnabled);
        SetSettingValue<Percent>(MKH4Config.MotorStrengthName, settings, MKH4Config.MotorStrengthGroupName, MKH4Config.DefaultMotorStrengthPercent);

        // limits: one group per channel
        for (int channel = 0; channel < CHANNEL_COUNT; channel++)
        {
            var group = MKH4Config.LimitGroupName(channel);
            SetSettingValue(MKH4Config.MotorTypeName(channel), settings, group, MKH4Config.DefaultMotorType);
            SetSettingValue(MKH4Config.LimitEnabledName(channel), settings, group, MKH4Config.DefaultLimitEnabled);
            SetSettingValue<Percent>(MKH4Config.LimitMaxName(channel), settings, group, MKH4Config.DefaultLimitPercent);
            SetSettingValue<Percent>(MKH4Config.LimitMinName(channel), settings, group, MKH4Config.DefaultLimitPercent);
        }
    }

    public override DeviceType DeviceType => DeviceType.MKH4;

    public override int NumberOfChannels => CHANNEL_COUNT;

    protected override bool AutoConnectOnFirstConnect => false;

    // ------------------------------------------------------------------------------------------
    // channel capabilities (calibration and limits in the BrickController2 UI)
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// Every channel can be a normal motor. As servo (position control) it requires a motor with encoder.
    /// Other types (such as stepper) are not supported.
    /// </summary>
    public override bool IsOutputTypeSupported(int channel, ChannelOutputType outputType)
        => outputType switch
        {
            ChannelOutputType.NormalMotor => true,
            ChannelOutputType.ServoMotor => true,
            _ => false,
        };

    /// <summary>
    /// The base angle of a servo channel can be set with the calibration slider (see <see cref="ResetOutputAsync"/>).
    /// The channel type is not known before connecting, so every channel offers it.
    /// </summary>
    public override bool CanResetOutput(int channel) => true;

    /// <summary>
    /// The max servo angle is used as software limit of the position range (center +/- max angle).
    /// The module itself gets no limits.
    /// </summary>
    public override bool CanChangeMaxServoAngle(int channel) => true;

    /// <summary>
    /// "Auto calibration" does not search for mechanical end stops here.
    /// It defines the current shaft position as center (as base angle), see <see cref="AutoCalibrateOutputAsync"/>.
    /// </summary>
    public override bool CanAutoCalibrateOutput(int channel) => true;

    /// <summary>
    /// Takes over the channel configurations of the creation the same way WirelessProtocolBasedDevice does,
    /// because the base class BluetoothDevice does not pass them on. Then connects, and connects again (up to
    /// <see cref="CONNECT_MAX_ATTEMPTS"/> attempts, see <see cref="ShouldRetry"/>) if the link was lost during the
    /// connect setup. A lost attempt never reports "Connected" and never calls <paramref name="onDeviceDisconnected"/>.
    /// </summary>
    public override async Task<DeviceConnectionResult> ConnectAsync(
        bool reconnect,
        Action<Device> onDeviceDisconnected,
        IEnumerable<ChannelConfiguration> channelConfigurations,
        bool startOutputProcessing,
        bool requestDeviceInformation,
        CancellationToken token)
    {
        // The whole retry loop (including the pause between two attempts) is one connect call. A second caller that
        // arrives meanwhile is rejected like the base class rejects it (Error) and must not touch the running
        // attempt: replacing the current attempt would make its later, real link loss look outdated and drop it.
        if (!_connectGate.Wait(0))
        {
            return DeviceConnectionResult.Error;
        }

        try
        {
            return await ConnectWithRetriesAsync(reconnect, onDeviceDisconnected, channelConfigurations, startOutputProcessing, requestDeviceInformation, token).ConfigureAwait(false);
        }
        finally
        {
            // released on every path: success, failure, cancel and exception. DisconnectAsync never takes the gate.
            _connectGate.Release();
        }
    }

    /// <summary>
    /// The connect loop, only called by <see cref="ConnectAsync"/> while it holds the connect gate.
    /// </summary>
    private async Task<DeviceConnectionResult> ConnectWithRetriesAsync(
        bool reconnect,
        Action<Device> onDeviceDisconnected,
        IEnumerable<ChannelConfiguration> channelConfigurations,
        bool startOutputProcessing,
        bool requestDeviceInformation,
        CancellationToken token)
    {
        // The device is connected (or connecting) already: reject like the base class does. The base class is NOT
        // called here: while this call holds the connect gate nothing else connects, so a "Connected" device can only
        // become "Disconnected" by a loss, and a base call that then finds it disconnected would connect without a
        // fresh attempt. The state "Disconnecting" is no reason to reject: the old link is being torn down, the base
        // class waits for its lock and connects afterwards, with the fresh attempt that is begun below.
        if (DeviceState is DeviceState.Connected or DeviceState.Connecting)
        {
            return DeviceConnectionResult.Error;
        }

        // forget the configuration of the previous connection
        _channelConfigs.Clear();

        // build a dictionary, but for supported output types only
        var configs = new Dictionary<int, ChannelConfiguration>();
        foreach (var channelConfiguration in channelConfigurations.Where(c => IsOutputTypeSupported(c.Channel, c.ChannelOutputType)))
        {
            // if multiple configurations target the same channel, keep the last one
            configs[channelConfiguration.Channel] = channelConfiguration;
        }

        // store a configuration for every channel (the default for channels without one)
        for (int channel = 0; channel < CHANNEL_COUNT; channel++)
        {
            configs.TryGetValue(channel, out var config);
            _channelConfigs.Set(channel, ChannelConfig.From(config));
        }

        var startTime = _time.GetTimestamp();
        for (int attemptNumber = 1; ; attemptNumber++)
        {
            // retries are cut off when the whole call would take too long, the first attempt is not limited
            var elapsed = _time.GetElapsedTime(startTime);
            TimeSpan? deadline = attemptNumber == 1 ? null : CONNECT_TOTAL_LIMIT - elapsed;

            using var attempt = _linkGuard.BeginAttempt(token, deadline, _time);
            var result = await base.ConnectAsync(reconnect, onDeviceDisconnected, channelConfigurations, startOutputProcessing, requestDeviceInformation, attempt.Token).ConfigureAwait(false);
            if (result == DeviceConnectionResult.Ok)
            {
                // connected: from now on the hub needs its keep-alive, also without output processing
                StartKeepAlive();
                return result;
            }

            // the attempt failed, nothing of it may reach the device any more
            attempt.Retire();

            if (token.IsCancellationRequested)
            {
                return result;
            }

            if (!ShouldRetry(attempt, attemptNumber, _time.GetElapsedTime(startTime)))
            {
                // a cancellation by the deadline or by the lost link is an error for the caller, not a cancel
                return result == DeviceConnectionResult.Canceled ? DeviceConnectionResult.Error : result;
            }

            try
            {
                await Task.Delay(CONNECT_RETRY_PAUSE, _time, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return DeviceConnectionResult.Canceled;
            }
        }
    }

    /// <summary>
    /// A new attempt is only made if the link was lost during the connect setup (the hub was there, but dropped
    /// the link at once), attempts are left and there is still time. If the connect itself fails (hub not there,
    /// no services) or the hub does not answer on a working link, it is no use to try again at once.
    /// </summary>
    private static bool ShouldRetry(MKH4ConnectAttempt attempt, int attemptNumber, TimeSpan elapsed)
        => attempt.LinkLost && attemptNumber < CONNECT_MAX_ATTEMPTS && elapsed < CONNECT_RETRY_START_LIMIT;

    /// <summary>
    /// True if the platform reports the link as gone. A write or a subscription that fails while the device is
    /// not connected any more is a link loss, not a missing answer.
    /// </summary>
    private bool IsLinkDown() => _bleDevice is { State: BluetoothLEDeviceState.Disconnected };

    /// <summary>
    /// Called after a failed write: if the platform reports the link as gone, the current attempt is marked as lost
    /// (which cancels its token) and the request loop is left at once with an exception. The exception is needed
    /// because the cancellation of the token is delivered on a pool thread a moment later, until then the loop
    /// would write the request once more. A write that fails on a link that is still up changes nothing.
    /// </summary>
    private void CheckLinkAfterFailure()
    {
        var attempt = _linkGuard.Current;
        if (attempt is null)
        {
            return;
        }

        if (IsLinkDown())
        {
            attempt.ReportLinkLost();
        }

        attempt.ThrowIfLinkLost();
    }

    /// <summary>
    /// Moves a servo channel to the base angle selected with the calibration slider and makes it the new center.
    /// The value (-1..1) is scaled to degrees the same way as in the Technic Move implementation.
    /// The angle is relative to the current zero of the volatile module counter, see the class description.
    /// </summary>
    public override async Task ResetOutputAsync(int channel, float value, CancellationToken token)
    {
        var channelIndex = CheckChannel(channel);

        // value -1..1 -> base angle -180..180 degrees
        var baseAngle = Convert.ToInt32(value * MAX_BASE_ANGLE);

        await MoveServoToBaseAngleAsync(channelIndex, baseAngle, POSITION_REACHED_TIMEOUT, token).ConfigureAwait(false);
    }

    /// <summary>
    /// "Center here": makes the position the servo channel was last sent to (by the base angle move or a servo
    /// command, so where the shaft is) the new center and returns it as base angle (-1..1 = degrees / 180).
    /// The module counter is NOT reset (T028XX would make the next move land off, see the class description),
    /// the center is only changed in software: a connect with the returned base angle (rounded to whole
    /// degrees, as the channel setup page stores it) reaches the same shaft position.
    /// Nothing is sent to the module; the target is moved onto the rounded center (less than one degree).
    /// Fails (false, 0) if the channel has no known target (not centred yet, e.g. a channel that is not a servo
    /// or the page was not connected with a base angle) or if the position is outside -180..180 degrees,
    /// because such a base angle can neither be stored nor reproduced (no clamping, the shaft would end up
    /// somewhere else after a reconnect).
    /// </summary>
    public override Task<(bool Success, float BaseServoAngle)> AutoCalibrateOutputAsync(int channel, CancellationToken token)
    {
        var channelIndex = CheckChannel(channel);

        lock (_servoLock)
        {
            if (!_servoReady[channelIndex])
            {
                return Task.FromResult((false, 0F));
            }
        }

        // current position in whole degrees (the base angle is an integer number of degrees)
        var baseAngle = (int)Math.Round(_currentTargets[channelIndex] / _config.UnitsPerDegree(channelIndex));
        if (baseAngle < -MAX_BASE_ANGLE || baseAngle > MAX_BASE_ANGLE)
        {
            return Task.FromResult((false, 0F));
        }

        // the center is exactly what a reconnect computes from the base angle
        var center = AngleToPosition(channelIndex, baseAngle);
        _centerPositions[channelIndex] = center;
        _currentTargets[channelIndex] = center;

        // keep the output loop in sync, so that it holds the new center
        _servoTargets.SetOutput(channelIndex, center);

        return Task.FromResult((true, BaseAngleToValue(baseAngle)));
    }

    /// <summary>
    /// Converts a base angle in whole degrees to the value (-1..1) the UI turns back into the same degrees with
    /// <c>(int)(value * 180)</c>. The plain division can be a tiny bit too small in float precision
    /// (e.g. 113 / 180 * 180 = 112.99999), which the truncation would turn into the wrong angle,
    /// so the value is moved to the next float away from zero until the round trip is exact.
    /// </summary>
    internal static float BaseAngleToValue(int baseAngle)
    {
        var value = baseAngle / (float)MAX_BASE_ANGLE;
        while ((int)(value * MAX_BASE_ANGLE) != baseAngle)
        {
            value = baseAngle > 0 ? MathF.BitIncrement(value) : MathF.BitDecrement(value);
        }

        return value;
    }

    /// <summary>
    /// Stores the requested value of a channel. The value is not sent here,
    /// the output loop (<see cref="ProcessOutputsAsync"/>) picks it up from the buffer.
    /// </summary>
    public override void SetOutput(int channelNo, float value)
    {
        // validate the channel index (CheckChannel returns the index if it is valid)
        var channel = CheckChannel(channelNo);

        // limit the value to -1..1
        value = CutOutputValue(value);

        if (IsServoChannel(channel))
        {
            // position control
            SetServoOutput(channel, value);
            return;
        }

        // speed control: scale to -0x7FFF..0x7FFF, the group detects changes and schedules the transmission
        _outputValues.SetOutput(channel, (int)(value * 0x7FFF));
    }

    /// <summary>
    /// Calculates the target position of a servo channel from the value (-1..1).
    /// The range is limited by the max servo angle: center +/- max angle (software limit).
    /// </summary>
    private void SetServoOutput(int channel, float value)
    {
        // ignore the value as long as the center position is not known
        lock (_servoLock)
        {
            if (!_servoReady[channel])
            {
                return;
            }
        }

        // angle relative to the center, never larger than the configured max servo angle
        var angle = value * GetMaxServoAngle(channel);
        var target = _centerPositions[channel] + AngleToPosition(channel, angle);

        // the group detects whether the target changed and schedules the transmission
        _currentTargets[channel] = target;
        _servoTargets.SetOutput(channel, target);
    }

    /// <summary>
    /// True if the channel is configured as servo (position control with encoder).
    /// </summary>
    private bool IsServoChannel(int channel) => _channelConfigs.Get(channel).OutputType == ChannelOutputType.ServoMotor;

    /// <summary>
    /// Max servo angle of the channel in degrees, falls back to the default if none is configured
    /// (same logic as in WirelessProtocolBasedDevice).
    /// </summary>
    private int GetMaxServoAngle(int channel)
    {
        var maxServoAngle = _channelConfigs.Get(channel).MaxServoAngle;
        return maxServoAngle > 0 ? maxServoAngle : DEFAULT_MAX_SERVO_ANGLE;
    }

    /// <summary>
    /// True if at least one channel is configured as servo.
    /// </summary>
    private bool HasServoChannels()
    {
        for (int channel = 0; channel < CHANNEL_COUNT; channel++)
        {
            if (IsServoChannel(channel))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Converts an angle in degrees to encoder position units of the motor type set for the channel.
    /// Known limitation: if the motor type is changed while a servo channel is already centred, its center
    /// position stays in the old units until the next calibration or base angle move.
    /// </summary>
    internal int AngleToPosition(int channel, double angle)
        => (int)Math.Round(angle * _config.UnitsPerDegree(channel));

    /// <summary>
    /// Makes the given base angle the center of a servo channel and moves the motor there.
    /// The base angle is relative to the current zero of the (volatile) module counter.
    /// Returns true if the module confirmed that the position was reached.
    /// </summary>
    private async Task<bool> MoveServoToBaseAngleAsync(int channel, int baseAngle, TimeSpan timeout, CancellationToken token)
    {
        // the center is the base angle relative to the zero of the module counter
        var center = AngleToPosition(channel, baseAngle);

        _centerPositions[channel] = center;
        _currentTargets[channel] = center;
        lock (_servoLock)
        {
            _servoReady[channel] = true;
        }

        // keep the output loop in sync, so that it does not move the motor somewhere else afterwards
        _servoTargets.SetOutput(channel, center);

        // move there directly, the output loop may not be running (e.g. on the calibration page)
        var targets = new int?[CHANNEL_COUNT];
        targets[channel] = center;
        var payload = BuildPositionPayload(targets, _config.MoveSpeed);

        return payload is not null && await SendPositionAndWaitAsync(BuildMessage('3', payload), timeout, token).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------------------------------
    // BLE services and notifications
    // ------------------------------------------------------------------------------------------

    protected override async Task<bool> ValidateServicesAsync(IEnumerable<IGattService>? services, CancellationToken token)
    {
        // ---- service AE3A: write characteristic (commands) and notify characteristic (responses) ----
        var service_AE3A = services?.FirstOrDefault(s => s.Uuid == MOULD_KING_HUB_SERVICE_AE3A_UUID);

        // CanNotify = false
        _characteristic_AE3B_Write_No_Response = service_AE3A?.Characteristics?.FirstOrDefault(c => c.Uuid == MOULD_KING_HUB_WRITE_NO_RESPONSE_AE3B_UUID);

        // CanNotify = true
        _characteristic_AE3C_Notify = service_AE3A?.Characteristics?.FirstOrDefault(c => c.Uuid == MOULD_KING_HUB_NOTIFY_AE3C_UUID);
        if (_characteristic_AE3C_Notify is not null)
        {
            // the notifications are enabled right after the service discovery, a failure on a dead link
            // ends the attempt at once (no answer could arrive anyway)
            if (!await _bleDevice!.EnableNotificationAsync(_characteristic_AE3C_Notify, token) && IsLinkDown())
            {
                _linkGuard.Current?.ReportLinkLost();
                return false;
            }
        }

        // both characteristics are required for the protocol
        return _characteristic_AE3B_Write_No_Response != null && _characteristic_AE3C_Notify != null;
    }

    protected override void OnCharacteristicChanged(Guid characteristicGuid, byte[] data)
    {
        // only the AE3C notifications use the T...W protocol
        if (characteristicGuid != MOULD_KING_HUB_NOTIFY_AE3C_UUID)
        {
            return;
        }

        var completeMessages = new List<string>();

        lock (_notificationLock)
        {
            // append the new packet to what is left over from earlier packets
            _notificationBuffer.Append(Encoding.ASCII.GetString(data));

            // extract all complete messages ('T' ... 'W'), payloads only contain hex digits, '+' and '-'
            // (the module may send several messages in one notification, e.g. "T017b1WT027300W")
            while (true)
            {
                var text = _notificationBuffer.ToString();

                // find the start of the next message, anything before it is garbage
                var start = text.IndexOf('T');
                if (start < 0)
                {
                    _notificationBuffer.Clear();
                    break;
                }

                // find the end of the message
                var end = text.IndexOf('W', start);
                if (end < 0)
                {
                    // incomplete message, drop the garbage in front of it and wait for the next packet
                    _notificationBuffer.Remove(0, start);
                    break;
                }

                completeMessages.Add(text.Substring(start, end - start + 1));
                _notificationBuffer.Remove(0, end + 1);
            }
        }

        foreach (var message in completeMessages)
        {
            HandleMessage(message);

            // acknowledge every notification with a single 0x01 byte
            _ = AcknowledgeAsync();
        }
    }

    /// <summary>
    /// Response format: 'T' + payload length (2 hex digits) + command (2 hex digits, 0x7X for request X) + payload + 'W'
    /// Examples: T01711W (ready), T067E410012W (version), T027C02W (motor status),
    /// T027300W (position reached), T0A7A1-00336153W (motor position), T027800W (position reset),
    /// T027408W (port is being driven, sent about every 90 ms while a motor runs)
    /// </summary>
    private void HandleMessage(string message)
    {
        // shortest possible message is "T" + 2 digits length + 2 digits command + "W"
        if (message.Length < 6)
        {
            return;
        }

        var command = message.Substring(3, 2);
        var payload = message.Substring(5, message.Length - 6);

        // remember the response and look for a request that waits for it
        TaskCompletionSource<string>? pending;
        lock (_responseLock)
        {
            _lastResponses[command] = payload;
            _pendingRequests.TryGetValue(command, out pending);
        }

        // complete the waiting request (if any)
        pending?.TrySetResult(payload);
    }

    /// <summary>
    /// Sends the single 0x01 byte that acknowledges a notification.
    /// </summary>
    private async Task AcknowledgeAsync()
    {
        try
        {
            await _writeLock.WaitAsync().ConfigureAwait(false);
            try
            {
                // the task may run after the disconnect: BeforeDisconnectCleanup / DisconnectInternalAsync clear
                // these fields, so take local copies now (under the lock) and give up silently if they are gone
                var bleDevice = _bleDevice;
                var characteristic = _characteristic_AE3B_Write_No_Response;
                if (bleDevice is null || characteristic is null)
                {
                    return;
                }

                await bleDevice.WriteNoResponseAsync(characteristic, AckByte, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }
        catch
        {
            // ignore, the ack is best effort
        }
    }

    // ------------------------------------------------------------------------------------------
    // connect setup and device info
    // ------------------------------------------------------------------------------------------

    protected override async Task<bool> AfterConnectSetupAsync(bool requestDeviceInformation, CancellationToken token)
    {
        try
        {
            // forget everything left over from an earlier connection
            lock (_notificationLock)
            {
                _notificationBuffer.Clear();
            }

            lock (_responseLock)
            {
                _lastResponses.Clear();
            }

            lock (_servoLock)
            {
                Array.Clear(_servoReady);
            }

            // init sequence, every request is repeated until it is answered.
            // The first answer is the proof that the module is alive: without it the connection is not usable
            // (a lost link is noticed by the request and ends the setup with an exception)
            var ready = await RequestAsync(BuildMessage('1', "AABB"), token, FIRST_ANSWER_MAX_ATTEMPTS).ConfigureAwait(false); // T041AABBW -> T01711W (ready)
            if (ready is null)
            {
                CheckLinkAfterFailure();
                return false;
            }

            await RequestAsync('E', string.Empty, token).ConfigureAwait(false); // T00EW -> T067E410012W (version info)
            await RequestAsync('C', string.Empty, token).ConfigureAwait(false); // T00CW -> T027C02W (motor status)
            await RequestAsync('6', string.Empty, token).ConfigureAwait(false); // T006W -> T15760B0100030003+0279E999W (stored value, answer is not evaluated)

            // device settings: stall protection, motor strength and limits
            await ApplyConfigOnConnectAsync(_config, token).ConfigureAwait(false);

            if (requestDeviceInformation)
            {
                await ReadDeviceInfo(token).ConfigureAwait(false);
            }

            // servo channels: take over the configured base angle as center and move there,
            // like the Technic Move implementation does. The module counter starts at 0 at the
            // current shaft position after a power cycle, so the move is relative to that position.
            for (int channel = 0; channel < CHANNEL_COUNT; channel++)
            {
                if (!IsServoChannel(channel))
                {
                    continue;
                }

                var baseAngle = _channelConfigs.Get(channel).ServoBaseAngle;
                await MoveServoToBaseAngleAsync(channel, baseAngle, CONNECT_POSITION_TIMEOUT, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // the connection attempt was cancelled, let the caller handle it
            throw;
        }
        catch (Exception)
        {
            // any other setup failure is swallowed on purpose, the connection stays usable
        }

        // a loss right at the end of the setup still counts, afterwards it is a regular disconnect
        return _linkGuard.Current?.TryEstablish() ?? true;
    }

    /// <summary>
    /// Sends the device settings to the module after connecting, in this order: stall protection (always, with the
    /// configured value), motor strength (only if enabled), limits of every channel with enabled limits.
    /// Missing answers never abort the setup.
    /// </summary>
    private async Task ApplyConfigOnConnectAsync(MKH4Config config, CancellationToken token)
    {
        // T01F1W -> T017F1W (stall protection on)
        await RequestAsync(BuildStallProtectionMessage(config.StallProtection), token).ConfigureAwait(false);

        // the module keeps the strength until it is power cycled, so it is only sent on explicit request
        if (config.MotorStrengthEnabled)
        {
            await RequestAsync(BuildMotorStrengthMessage(config.MotorStrength), token).ConfigureAwait(false);
        }

        for (int channel = 0; channel < config.Limits.Length; channel++)
        {
            var limit = config.Limits[channel];
            if (limit.Enabled)
            {
                await RequestAsync(BuildLimitMessage(channel, limit.MinUnits, limit.MaxUnits), token).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Applies changed device settings to a connected module: only what changed is sent (stall protection,
    /// motor strength if enabled, limits of enabled channels), best effort. Nothing is sent if the module is not
    /// connected, the next connection applies everything. Switching the motor strength or the limits off sends
    /// nothing, the module keeps its state until it is power cycled. Changed channel flags are picked up by
    /// the output loop.
    /// </summary>
    protected override async Task OnDeviceSettingsUpdatedAsync()
    {
        var newConfig = MKH4Config.FromSettings(CurrentSettings);
        var oldConfig = Interlocked.Exchange(ref _config, newConfig);

        if (DeviceState != DeviceState.Connected || _bleDevice is null || _characteristic_AE3B_Write_No_Response is null)
        {
            return;
        }

        var changes = MKH4Config.GetChanges(oldConfig, newConfig);
        if (changes.IsEmpty)
        {
            return;
        }

        try
        {
            // do not block the settings page for long if the connection is bad
            using var cts = new CancellationTokenSource(SETTINGS_WRITE_TIMEOUT);

            if (changes.StallProtection)
            {
                await WriteMessageAsync(BuildStallProtectionMessage(newConfig.StallProtection), cts.Token).ConfigureAwait(false);
            }

            if (changes.MotorStrength)
            {
                await WriteMessageAsync(BuildMotorStrengthMessage(newConfig.MotorStrength), cts.Token).ConfigureAwait(false);
            }

            foreach (var channel in changes.LimitChannels)
            {
                var limit = newConfig.Limits[channel];
                await WriteMessageAsync(BuildLimitMessage(channel, limit.MinUnits, limit.MaxUnits), cts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // best effort, a failed write is ignored and the next connection applies everything
        }
    }

    /// <summary>
    /// The device info is read via the T...W protocol.
    /// </summary>
    private async Task ReadDeviceInfo(CancellationToken token)
    {
        // the version info was already requested during the init sequence
        string? payload;
        lock (_responseLock)
        {
            _lastResponses.TryGetValue("7E", out payload);
        }

        // ask again if there is no answer yet
        payload ??= await RequestAsync('E', string.Empty, token).ConfigureAwait(false);

        if (payload is not null)
        {
            ApplyVersionInfo(payload);
        }
    }

    /// <summary>
    /// T00EW response payload, e.g. "410012" for a module with hardware H4.0 and firmware V1.1.2.
    /// The layout is inferred from this single sample: byte 0 = model major (high nibble) and version major (low nibble),
    /// byte 1 = model minor, byte 2 = version minor (high nibble) and version patch (low nibble).
    /// </summary>
    private void ApplyVersionInfo(string payload)
    {
        // three bytes = six hex digits are expected
        if (payload.Length != 6 || !payload.All(Uri.IsHexDigit))
        {
            return;
        }

        var b0 = Convert.ToInt32(payload.Substring(0, 2), 16);
        var b1 = Convert.ToInt32(payload.Substring(2, 2), 16);
        var b2 = Convert.ToInt32(payload.Substring(4, 2), 16);

        HardwareVersion = $"H{b0 >> 4}.{b1}";
        FirmwareVersion = $"V{b0 & 0x0F}.{b2 >> 4}.{b2 & 0x0F}";
    }

    // ------------------------------------------------------------------------------------------
    // protocol helpers
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// Message format: 'T' + payload length (2 hex digits) + command (1 hex digit) + payload + 'W'
    /// </summary>
    internal static string BuildMessage(char command, string payload = "")
        => $"T{payload.Length:X2}{command}{payload}W";

    /// <summary>
    /// Formats the speed of one channel as one flag digit followed by 4 hex digits.
    /// </summary>
    internal static string FormatSpeed(int value, char flag)
    {
        // value: -0x7FFF..0x7FFF, the direction bit 0x8000 is set for negative values
        int speed = Math.Min(Math.Abs(value), 0x7FFF);
        if (value < 0)
        {
            speed |= 0x8000;
        }

        return flag + speed.ToString("X4");
    }

    /// <summary>
    /// Builds the payload of the position message (T303): for each channel 4 hex digits speed and 8 hex digits
    /// target position. The number of channels is the length of the targets array. Channels without a target are idle (speed 0, position 0).
    /// Returns null if no channel has a target.
    /// </summary>
    internal static string? BuildPositionPayload(int?[] targets, float speed)
    {
        // speed 0..1 scaled to 0..0x7FFF
        var speedValue = (int)(Math.Clamp(Math.Abs(speed), 0f, 1f) * 0x7FFF);

        var payload = new StringBuilder();
        var hasTarget = false;

        for (int channel = 0; channel < targets.Length; channel++)
        {
            if (targets[channel] is int target)
            {
                hasTarget = true;

                // direction bit 0x8000 is set for a positive target position, the position itself is unsigned
                var speedField = speedValue | (target >= 0 ? 0x8000 : 0);
                payload.Append(speedField.ToString("X4"));
                payload.Append(Math.Abs((long)target).ToString("X8"));
            }
            else
            {
                // idle channel
                payload.Append("8000");
                payload.Append("00000000");
            }
        }

        return hasTarget ? payload.ToString() : null;
    }

    /// <summary>
    /// Builds the payload of the simple motor start message (T144):
    /// for each channel one flag digit and 4 hex digits speed. The number of channels is the length of the values array,
    /// the flags array holds the flag digit of each channel (a missing entry means "limits not enabled").
    /// </summary>
    internal static string BuildSpeedPayload(ReadOnlySpan<int> values, ReadOnlySpan<char> flags)
    {
        var payload = new StringBuilder(values.Length * 5);
        for (int channel = 0; channel < values.Length; channel++)
        {
            payload.Append(FormatSpeed(values[channel], channel < flags.Length ? flags[channel] : MKH4Config.LimitDisabledFlag));
        }

        return payload.ToString();
    }

    /// <summary>
    /// Builds the speed message (T144) of all channels with the given flag digits.
    /// Takes a span, so it can be called directly with the values returned by the output group.
    /// </summary>
    private static string BuildSpeedMessage(ReadOnlySpan<int> values, ImmutableArray<char> flags)
        => BuildMessage('4', BuildSpeedPayload(values, flags.AsSpan()));

    /// <summary>
    /// Builds the stall protection message (T01F1W = on, T01F0W = off).
    /// </summary>
    internal static string BuildStallProtectionMessage(bool enabled) => BuildMessage('F', enabled ? "1" : "0");

    /// <summary>
    /// Builds the motor strength message (T02bXXW), XX = strength 0..100 % as 2 hex digits (00..64).
    /// Values outside the range are clamped.
    /// </summary>
    internal static string BuildMotorStrengthMessage(int percent)
        => BuildMessage('b', Math.Clamp(percent, 0, 100).ToString("X2"));

    /// <summary>
    /// Builds the limit message (T149) of one channel: motor mask (2 hex digits), then the positive limit
    /// and the negative limit, each as sign and 8 hex digits. The module treats limits with an absolute value
    /// below 1000 as 0, which is done here as well.
    /// </summary>
    /// <param name="channel">Channel index (0 = A).</param>
    /// <param name="minUnits">Negative limit in encoder units (zero or negative).</param>
    /// <param name="maxUnits">Positive limit in encoder units (zero or positive).</param>
    internal static string BuildLimitMessage(int channel, int minUnits, int maxUnits)
        => BuildMessage('9', (1 << channel).ToString("X2") + FormatLimit(maxUnits) + FormatLimit(minUnits));

    /// <summary>
    /// Formats a limit value as sign and 8 hex digits, small values are sent as +00000000.
    /// </summary>
    private static string FormatLimit(int value)
    {
        var magnitude = Math.Abs((long)value);
        if (magnitude < MKH4Config.MinLimitUnits)
        {
            return "+00000000";
        }

        return (value >= 0 ? '+' : '-') + magnitude.ToString("X8");
    }

    /// <summary>
    /// Command of the response to a request: 0x7X for request X (the digit is case-sensitive, e.g. 7b for b).
    /// </summary>
    internal static string GetResponseCommand(char command) => "7" + command;

    /// <summary>
    /// Builds the message that announces the end of the session (T002W). The module does not answer it.
    /// </summary>
    internal static string BuildDisconnectMessage() => BuildMessage('2');

    /// <summary>
    /// Writes a complete message, split into packets of at most 20 characters.
    /// </summary>
    private async Task<bool> WriteMessageAsync(string message, CancellationToken token)
    {
        var bytes = Encoding.ASCII.GetBytes(message);

        // no other write may be interleaved between the packets of one message
        await _writeLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // a disconnect clears these fields, take local copies under the lock and fail cleanly if they are gone
            var bleDevice = _bleDevice;
            var characteristic = _characteristic_AE3B_Write_No_Response;
            if (bleDevice is null || characteristic is null)
            {
                return false;
            }

            for (int offset = 0; offset < bytes.Length; offset += MAX_PACKET_LENGTH)
            {
                var chunk = bytes.AsSpan(offset, Math.Min(MAX_PACKET_LENGTH, bytes.Length - offset)).ToArray();
                if (!await bleDevice.WriteNoResponseAsync(characteristic, chunk, token).ConfigureAwait(false))
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Sends a position message and waits for the "position reached" notification (T027300W, command 73).
    /// Returns true if it arrived within the timeout.
    /// </summary>
    private async Task<bool> SendPositionAndWaitAsync(string message, TimeSpan timeout, CancellationToken token)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        // register before sending, so the notification can not be missed
        lock (_responseLock)
        {
            _pendingRequests["73"] = tcs;
        }

        try
        {
            if (!await WriteMessageAsync(message, token).ConfigureAwait(false))
            {
                return false;
            }

            var completed = await Task.WhenAny(tcs.Task, Task.Delay(timeout, _time, token)).ConfigureAwait(false);
            return completed == tcs.Task;
        }
        finally
        {
            // unregister, but only if it was not replaced by a newer one in the meantime
            lock (_responseLock)
            {
                if (_pendingRequests.TryGetValue("73", out var current) && current == tcs)
                {
                    _pendingRequests.Remove("73");
                }
            }
        }
    }

    /// <summary>
    /// Sends a request and repeats it until the matching response (0x7X for request X) arrives.
    /// Returns the payload of the response or null after too many attempts.
    /// </summary>
    private Task<string?> RequestAsync(char command, string payload, CancellationToken token)
        => RequestAsync(BuildMessage(command, payload), token);

    /// <summary>
    /// Sends a complete request message and repeats it until the matching response arrives.
    /// The command digit of the message is at index 3 ('T' + 2 length digits + command).
    /// A write that fails because the link is gone ends a connect setup at once.
    /// </summary>
    private async Task<string?> RequestAsync(string message, CancellationToken token, int maxAttempts = REQUEST_MAX_ATTEMPTS)
    {
        // a request X is answered with a message with the command 7X
        var responseCommand = GetResponseCommand(message[3]);
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        // register the request before sending, so the response can not be missed
        lock (_responseLock)
        {
            _pendingRequests[responseCommand] = tcs;
        }

        try
        {
            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                token.ThrowIfCancellationRequested();

                // (re)send the request, a failed write is simply tried again in the next round,
                // unless it failed because the link is gone
                if (!await WriteMessageAsync(message, token).ConfigureAwait(false))
                {
                    CheckLinkAfterFailure();
                }

                // wait a short time for the response before repeating the request
                var completed = await Task.WhenAny(tcs.Task, Task.Delay(REQUEST_RETRY_DELAY, _time, token)).ConfigureAwait(false);
                if (completed == tcs.Task)
                {
                    return tcs.Task.Result;
                }
            }

            // no answer after all retries
            return null;
        }
        finally
        {
            // unregister the request, but only if it was not replaced by a newer one in the meantime
            lock (_responseLock)
            {
                if (_pendingRequests.TryGetValue(responseCommand, out var current) && current == tcs)
                {
                    _pendingRequests.Remove(responseCommand);
                }
            }
        }
    }

    // ------------------------------------------------------------------------------------------
    // position helpers
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// Moves one motor to an absolute position (message T303, confirmed by "T027300W" when reached).
    /// The position is relative to the current zero of the volatile module counter.
    /// Not used by the BrickController2 UI. Note that a T144 message (normal motors) may cancel a running move.
    /// </summary>
    internal Task<bool> MoveToPositionAsync(int channelNo, float speed, int targetPosition, CancellationToken token)
    {
        var channelIndex = CheckChannel(channelNo);

        // only the selected channel gets a target, all others are idle
        var targets = new int?[CHANNEL_COUNT];
        targets[channelIndex] = targetPosition;

        return WriteMessageAsync(BuildMessage('3', BuildPositionPayload(targets, speed)!), token);
    }

    /// <summary>
    /// Reads the current position of one motor (T02AXXW -> T0A7AX+/-PPPPPPPPW).
    /// </summary>
    internal async Task<int?> GetPositionAsync(int channelNo, CancellationToken token)
    {
        var channelIndex = CheckChannel(channelNo);

        // the motor is selected with a bitmask (bit 0 = A ... bit 3 = D) in two hex digits
        var response = await RequestAsync('A', (1 << channelIndex).ToString("X2"), token).ConfigureAwait(false);

        // payload: motor digit (1..4), sign, 8 hex digits, e.g. "1-00336153"
        if (response is null || response.Length != 10 || response[0] != (char)('1' + channelIndex))
        {
            return null;
        }

        var value = (int)Convert.ToInt64(response.Substring(2), 16);
        return response[1] == '-' ? -value : value;
    }

    // ------------------------------------------------------------------------------------------
    // disconnect
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// Called by the base class while the connection is still up (after the output loop was stopped).
    /// The module keeps the last speed values (they are not resent by the module), so stop all motors.
    /// </summary>
    protected override async ValueTask BeforeDisconnectAsync(CancellationToken token)
    {
        await base.BeforeDisconnectAsync(token);

        // no keep-alive may follow the stop message (also reached when the link was lost)
        await StopKeepAliveAsync().ConfigureAwait(false);

        await SendStopAsync().ConfigureAwait(false);

        // tell the module that the session ends, it does not answer
        await SendBestEffortAsync(BuildDisconnectMessage()).ConfigureAwait(false);
    }

    protected override void BeforeDisconnectCleanup()
    {
        // no response can arrive any more
        lock (_responseLock)
        {
            _pendingRequests.Clear();
        }

        // the centers have to be set again after the next connect
        lock (_servoLock)
        {
            Array.Clear(_servoReady);
        }

        // the characteristics are invalid after the disconnect
        _characteristic_AE3B_Write_No_Response = null;
        _characteristic_AE3C_Notify = null;
    }

    // ------------------------------------------------------------------------------------------
    // keep-alive
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// Starts the keep-alive loop. Called once per successful connect, after the state is "Connected", so the
    /// connect retries never send a keep-alive. A loop that is still running is replaced.
    /// </summary>
    private void StartKeepAlive()
    {
        var cts = new CancellationTokenSource();
        Task? previousTask;
        CancellationTokenSource? previousCts;

        lock (_keepAliveLock)
        {
            previousCts = _keepAliveCts;
            previousTask = _keepAliveTask;
            _keepAliveCts = cts;
            _keepAliveTask = Task.Run(() => RunKeepAliveAsync(cts.Token));
        }

        // never two sources at once
        previousCts?.Cancel();
        previousTask?.ContinueWith(_ => previousCts?.Dispose(), TaskScheduler.Default);
    }

    /// <summary>
    /// Stops the keep-alive loop and waits until it has ended, so nothing is written afterwards.
    /// Does nothing if no loop runs (e.g. a failed connect attempt).
    /// </summary>
    private async Task StopKeepAliveAsync()
    {
        CancellationTokenSource? cts;
        Task? task;

        lock (_keepAliveLock)
        {
            cts = _keepAliveCts;
            task = _keepAliveTask;
            _keepAliveCts = null;
            _keepAliveTask = null;
        }

        if (cts is null || task is null)
        {
            return;
        }

        cts.Cancel();
        await task.ConfigureAwait(false); // RunKeepAliveAsync never throws
        cts.Dispose();
    }

    /// <summary>
    /// Sends the keep-alive request (T00CW) about every second while the device is connected. Fire and forget:
    /// the answer is not awaited here (the notification handler only updates the motor status), so it does not
    /// interfere with RequestAsync. The write lock keeps its packets apart from other messages.
    /// </summary>
    private async Task RunKeepAliveAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(HEARTBEAT_INTERVAL, _time, token).ConfigureAwait(false);

                // a missed keep-alive is harmless: the next one follows, and a lost link ends the loop via the disconnect
                if (DeviceState == DeviceState.Connected)
                {
                    await WriteMessageAsync(BuildMessage('C'), token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // stopped by a disconnect
        }
    }

    // ------------------------------------------------------------------------------------------
    // output loop
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// Output loop: sends the buffered speed values (T144) and target positions (T303) whenever they changed.
    /// The keep-alive request (T00CW) is not sent here but by <see cref="RunKeepAliveAsync"/>.
    /// </summary>
    protected override async Task ProcessOutputsAsync(CancellationToken token)
    {
        try
        {
            // reset all values to 0 and force an initial transmission,
            // start with an all-zero message
            _outputValues.Initialize();
            _lastSentFlags = _config.ChannelFlags;

            // servo channels: hold the center position, the targets set during the connect setup were cleared above
            _servoTargets.Initialize();
            for (int channel = 0; channel < CHANNEL_COUNT; channel++)
            {
                if (IsServoReady(channel))
                {
                    _servoTargets.SetOutput(channel, _centerPositions[channel]);

                    // the shaft is driven to the center now, so that is where "center here" has to start from
                    _currentTargets[channel] = _centerPositions[channel];
                }
            }

            // time since the last successful transmission, used for the periodic resend
            var lastSent = Stopwatch.StartNew();

            while (!token.IsCancellationRequested)
            {
                // one settings snapshot per iteration
                var flags = _config.ChannelFlags;

                // The messages are built synchronously BEFORE the await: the spans of the output groups can not
                // live across an await, so only the finished message string is handed to the async write.

                // ---- normal motors: speed values ----
                if (TryBuildSpeedMessage(flags, out var speedMessage))
                {
                    // the values changed (or a previous attempt failed), so send them
                    if (await SendSpeedMessageAsync(speedMessage, flags, token).ConfigureAwait(false))
                    {
                        // tell the group that these values were applied, so they are not sent again
                        _outputValues.Commit();
                        lastSent.Restart();
                    }
                }
                else if (!flags.AsSpan().SequenceEqual(_lastSentFlags.AsSpan()))
                {
                    // the channel flags changed (limit enabled/disabled): send the last values once with the new flags
                    // (null = nothing to resend, so the new flags are just taken over)
                    var resendMessage = BuildResendMessage(flags);
                    if (resendMessage is null || await SendSpeedMessageAsync(resendMessage, flags, token).ConfigureAwait(false))
                    {
                        _lastSentFlags = flags;
                        lastSent.Restart();
                    }
                }
                else if (lastSent.Elapsed > RESEND_DELAY)
                {
                    // nothing changed for a while: send the last values again as a safety net,
                    // the group does not offer a periodic resend, so its committed values are sent
                    var resendMessage = BuildResendMessage(flags);
                    if (resendMessage is null)
                    {
                        // nothing to resend, check again after the delay
                        lastSent.Restart();
                    }
                    else if (await SendSpeedMessageAsync(resendMessage, flags, token).ConfigureAwait(false))
                    {
                        lastSent.Restart();
                    }
                }

                // ---- servo channels: target positions ----
                if (TryBuildServoMessage(out var servoMessage))
                {
                    // null = no servo channel is ready, nothing to move (counts as sent)
                    if (servoMessage is null || await WriteMessageAsync(servoMessage, token).ConfigureAwait(false))
                    {
                        _servoTargets.Commit();
                    }
                }

                // short pause between two iterations
                await Task.Delay(SEND_DELAY, token).ConfigureAwait(false);
            }
        }
        catch
        {
            // cancellation or connection loss ends the loop,
            // the stop message is sent by BeforeDisconnectAsync
        }
    }

    /// <summary>
    /// True if the center position of the servo channel is known.
    /// </summary>
    private bool IsServoReady(int channel)
    {
        lock (_servoLock)
        {
            return _servoReady[channel];
        }
    }

    /// <summary>
    /// Builds the speed message (T144) from the values buffered in the group.
    /// Returns false if there is nothing to send (no changed values and no failed previous attempt).
    /// This is a synchronous method, because the span returned by the group can not be used in an async method.
    /// </summary>
    private bool TryBuildSpeedMessage(ImmutableArray<char> flags, out string message)
    {
        if (!_outputValues.TryGetValues(out var values))
        {
            message = string.Empty;
            return false;
        }

        message = BuildSpeedMessage(values, flags);
        return true;
    }

    /// <summary>
    /// Builds the speed message (T144) for the periodic resend (or the resend after a flag change) from the
    /// last committed (successfully sent) values of the group. They are all zero after <c>Initialize</c>
    /// of the group, so a new output loop starts with an all-zero message.
    /// Without servo channels the values (also zeros) are always resent as a safety net for a lost "stop".
    /// With servo channels only running motors are refreshed (at least one value is not 0),
    /// because a T144 message could cancel a position move.
    /// Returns null if nothing is to be resent.
    /// </summary>
    private string? BuildResendMessage(ImmutableArray<char> flags)
    {
        // small fixed-size buffer on the stack, so no array is needed
        Span<int> values = stackalloc int[CHANNEL_COUNT];
        _outputValues.CopyCommittedValues(values);

        if (HasServoChannels() && !values.ContainsAnyExcept(0))
        {
            return null;
        }

        return BuildSpeedMessage(values, flags);
    }

    /// <summary>
    /// Builds the position message (T303) from the target positions buffered in the group.
    /// Returns false if there is nothing to send. If it returns true with a null message, the targets changed,
    /// but no servo channel is ready, so there is nothing to move and the targets count as sent.
    /// This is a synchronous method, because the span returned by the group can not be used in an async method.
    /// </summary>
    private bool TryBuildServoMessage(out string? message)
    {
        message = null;
        if (!_servoTargets.TryGetValues(out var targets))
        {
            return false;
        }

        // only servo channels with a known center get a target
        var positions = new int?[CHANNEL_COUNT];
        for (int channel = 0; channel < CHANNEL_COUNT; channel++)
        {
            positions[channel] = IsServoReady(channel) ? targets[channel] : null;
        }

        var payload = BuildPositionPayload(positions, _config.MoveSpeed);
        message = payload is null ? null : BuildMessage('3', payload);
        return true;
    }

    /// <summary>
    /// Sends a stop message (zero speed) for all channels, best effort with a short timeout.
    /// </summary>
    private Task SendStopAsync()
        => SendBestEffortAsync(BuildSpeedMessage(new int[CHANNEL_COUNT], _config.ChannelFlags));

    /// <summary>
    /// Writes a message with a short timeout and ignores any failure, used while the connection is closing.
    /// </summary>
    private async Task SendBestEffortAsync(string message)
    {
        try
        {
            // the connection may be dying, so do not wait longer than half a second
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            await WriteMessageAsync(message, cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // best effort, the connection may already be gone
        }
    }

    /// <summary>
    /// Writes a finished speed message (T144, simple motor start) of all channels.
    /// Servo channels always have the value 0 in it. On success the flags are remembered as last sent.
    /// </summary>
    private async Task<bool> SendSpeedMessageAsync(string message, ImmutableArray<char> flags, CancellationToken token)
    {
        if (!await WriteMessageAsync(message, token).ConfigureAwait(false))
        {
            return false;
        }

        _lastSentFlags = flags;
        return true;
    }
}
