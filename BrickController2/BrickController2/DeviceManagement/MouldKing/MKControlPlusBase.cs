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
/// Common base class of the MouldKing "Control Plus" style hubs (MKH4.0 with four ports, MKH6.0 with six ports).
/// The protocol is the same for all of them, only the number of motor ports differs (see <see cref="ChannelCount"/>).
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
internal abstract class MKControlPlusBase : BluetoothDevice
{
    /// <summary>
    /// Number of motor ports (A, B, C, ...) of the hub. All per-channel buffers, masks and settings use it.
    /// </summary>
    protected int ChannelCount { get; }

    /// <summary>
    /// True if the position rules of the MKH6.0 firmware apply (see <see cref="MKControlPlusPositionRules"/>): pre-telegram
    /// before a target of the last port that is not higher than the last one, no speed message while a move runs,
    /// at least 200 ms between position messages. Only the MKH6.0 enables this, the MKH4.0 sequence stays unchanged
    /// (the rules are not verified for port D). Read once by the constructor, so it must be a constant.
    /// </summary>
    protected virtual bool UsesPositionRules => false;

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
    /// How often one packet of a message is tried before the whole message counts as failed. A platform may
    /// refuse a write for a moment (Android: the previous GATT operation is still in progress), the retry
    /// completes the message instead of leaving a torn one (first packet without the closing 'W').
    /// </summary>
    private const int PACKET_MAX_ATTEMPTS = 4;

    /// <summary>
    /// Wait time between two attempts of one packet.
    /// </summary>
    private static readonly TimeSpan PACKET_RETRY_DELAY = TimeSpan.FromMilliseconds(10);

    /// <summary>
    /// Pause of the output loop after a failed speed write, so that a broken link is not hammered at the loop rate.
    /// </summary>
    private static readonly TimeSpan WRITE_FAILURE_PAUSE = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// max number of characters per BLE write (default ATT MTU of 23 minus 3 bytes header).
    /// Longer messages are split into several packets, the module reassembles them up to the closing 'W'.
    /// A larger MTU would allow a single write, but there is no MTU API in the BLE abstraction.
    /// </summary>
    private const int MAX_PACKET_LENGTH = 20;

    /// <summary>
    /// Upper time limit for writing a message after its first packet was started. A cancel of the caller (for example
    /// the end of the output loop by a disconnect) is only honoured before the first packet: a message that was started is
    /// written completely, otherwise the next message would follow a torn one and the hub has to resynchronise on it.
    /// The limit keeps a hanging write from blocking the disconnect.
    /// </summary>
    private static readonly TimeSpan MESSAGE_COMPLETION_TIMEOUT = TimeSpan.FromSeconds(1);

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
    /// after the link was lost during the connect (see <see cref="ShouldRetryAsync"/>).
    /// </summary>
    private const int CONNECT_MAX_ATTEMPTS = 3;

    /// <summary>
    /// A platform connect that ends without services within this time counts as a link lost inside the connect
    /// (the platforms swallow the disconnect callback in that phase) and is retried. A device that is not there
    /// or a platform timeout takes longer and is not retried.
    /// </summary>
    private static readonly TimeSpan CONNECT_EARLY_FAILURE_LIMIT = TimeSpan.FromSeconds(3);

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
    /// Max time to wait for the answer (T027300W) to a pre-telegram of the position rules. The answer normally
    /// arrives after 50-460 ms; if it never comes the real telegram is sent anyway. The answer is only waited for
    /// so that it is not mistaken for the answer of the real message, it does not shorten the 500 ms gap.
    /// </summary>
    private static readonly TimeSpan PRE_TELEGRAM_ANSWER_TIMEOUT = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Every notification is acknowledged with a single 0x01 byte.
    /// </summary>
    private static readonly byte[] AckByte = { 0x01 };

    /// <summary>
    /// Service UUID the module advertises, used to detect it while scanning.
    /// </summary>
    internal static readonly Guid MOULD_KING_HUB_SCAN_SERVICE_UUID = BluetoothLowEnergy.GetGuid(0xaf30);

    /// <summary>
    /// GATT service AE3A: the actual control service of the module (contains the characteristics AE3B and AE3C).
    /// </summary>
    private static readonly Guid MOULD_KING_HUB_SERVICE_AE3A_UUID = BluetoothLowEnergy.GetGuid(0xae3a);

    /// <summary>
    /// Characteristic AE3B of service AE3A: the commands are written here (write without response).
    /// </summary>
    private static readonly Guid MOULD_KING_HUB_WRITE_NO_RESPONSE_AE3B_UUID = BluetoothLowEnergy.GetGuid(0xae3b);

    /// <summary>
    /// Characteristic AE3C of service AE3A: the module sends its answers and notifications here (notify).
    /// </summary>
    private static readonly Guid MOULD_KING_HUB_NOTIFY_AE3C_UUID = BluetoothLowEnergy.GetGuid(0xae3c);

    /// <summary>
    /// Current device settings. The snapshot is replaced as a whole when the settings change, so the output loop
    /// and the notification thread never read half-updated settings.
    /// </summary>
    private volatile MKControlPlusConfig _config;

    /// <summary>
    /// Channel flags of the last speed message that was sent. A change of the flags forces one resend
    /// of the last speed values. Only used by the output loop.
    /// </summary>
    private ImmutableArray<char> _lastSentFlags;

    /// <summary>
    /// Speed message (with the flags it was built with) whose write failed. The output group hands out a changed
    /// value only a few times (<c>MAX_SEND_ATTEMPTS</c>), so without this the requested value would be lost after
    /// a few failed writes and only the old committed values would be resent. Null if nothing is pending.
    /// Only used by the output loop.
    /// </summary>
    private (string Message, ImmutableArray<char> Flags)? _unsentSpeed;

    /// <summary>
    /// Number of failed message writes in a row, for the Release trace (only the first failure and the
    /// recovery are traced, not every one of the 50 attempts per second).
    /// </summary>
    private int _writeFailuresInRow;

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

    /// <summary>
    /// Guards <see cref="_servoReady"/>, which is read by the output loop and written by the calibration and
    /// the connect setup. Only the flags are locked, the position arrays are written by one thread at a time.
    /// </summary>
    private readonly object _servoLock = new object();

    /// <summary>
    /// Serializes all writes to AE3B, because the ACK bytes are written from the notification callback
    /// while the output loop and the requests write at the same time.
    /// </summary>
    private readonly SemaphoreSlim _writeLock = new SemaphoreSlim(1, 1);

    /// <summary>
    /// Collects the characters of received notifications. A message can be split into several BLE packets,
    /// so the text is kept until the closing 'W' arrives. Guarded by <see cref="_notificationLock"/>.
    /// </summary>
    private readonly StringBuilder _notificationBuffer = new StringBuilder();

    /// <summary>
    /// Guards <see cref="_notificationBuffer"/> (filled by the notification callback, cleared by the connect setup).
    /// </summary>
    private readonly object _notificationLock = new object();

    /// <summary>
    /// Requests that wait for an answer. Key: command of the expected response (two hex digits, e.g. "7E"),
    /// value: completed with the payload of the response when it arrives. Guarded by <see cref="_responseLock"/>.
    /// </summary>
    private readonly Dictionary<string, TaskCompletionSource<string>> _pendingRequests = new();

    /// <summary>
    /// Latest payload received for each response command (key: command, e.g. "7E"; value: payload text without
    /// command and framing). Lets a caller read the last known value without sending a request.
    /// Guarded by <see cref="_responseLock"/>.
    /// </summary>
    private readonly Dictionary<string, string> _lastResponses = new();

    /// <summary>
    /// Guards <see cref="_pendingRequests"/> and <see cref="_lastResponses"/>: the notification thread completes
    /// requests and stores responses while request callers register and remove their waiters.
    /// </summary>
    private readonly object _responseLock = new object();

    /// <summary>
    /// Characteristic AE3B (write without response) of the module, null while not connected. All commands and the
    /// ACK bytes are written to it.
    /// </summary>
    private IGattCharacteristic? _characteristic_AE3B_Write_No_Response;

    /// <summary>
    /// Characteristic AE3C (notify) of the module, null while not connected. Answers and notifications of the module
    /// arrive here.
    /// </summary>
    private IGattCharacteristic? _characteristic_AE3C_Notify;

    /// <summary>
    /// Follows the connection attempts and the callbacks of the platform, see <see cref="MKControlPlusConnectAttempt"/>.
    /// </summary>
    private readonly MKControlPlusLinkGuard _linkGuard;

    /// <summary>
    /// Time source of all waiting during connect and requests (replaced by a manual one in tests).
    /// </summary>
    private readonly TimeProvider _time;

    /// <summary>
    /// The platform BLE service, asked whether Bluetooth is on before an early failure is retried.
    /// </summary>
    private readonly IBluetoothLEService _platformBle;

    /// <summary>
    /// Position rules of the hub firmware (pre-telegram, no speed message during a move, gap between position messages),
    /// null if the hub does not use them (see <see cref="UsesPositionRules"/>).
    /// </summary>
    private readonly MKControlPlusPositionRules? _positionRules;

    /// <summary>
    /// Serialises the multi-step position sequence (pre-telegram, gap, real telegram) of the output loop, the connect
    /// setup and the calibration, so that two sequences never interleave.
    /// </summary>
    private readonly SemaphoreSlim _positionLock = new(1, 1);

    /// <summary>
    /// Allows one running <see cref="ConnectAsync"/> call at a time (the whole retry loop, pauses included).
    /// </summary>
    private readonly SemaphoreSlim _connectGate = new(1, 1);

    /// <summary>
    /// Guards <see cref="_retryStopCts"/> (set by the connect call, read by DisconnectAsync on another thread).
    /// </summary>
    private readonly object _retryStopLock = new();

    /// <summary>
    /// Stop signal of the running connect loop, null while no connect call runs. DisconnectAsync cancels it, so a
    /// disconnect during the retry pause (when the device is Disconnected and the base class has nothing to tear
    /// down) still ends the loop. It is NOT passed to a running attempt: a disconnect during an attempt waits for
    /// that attempt like before, it only prevents any further attempt.
    /// </summary>
    private CancellationTokenSource? _retryStopCts;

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

    /// <summary>
    /// Creates the device. Every concrete hub class has exactly one public constructor that calls this one,
    /// so that Autofac and the tests use the same path.
    /// </summary>
    /// <remarks>
    /// The link guard has to be shared between this device and the guarded BLE service that is handed to the base class.
    /// The base constructor call is the only place where the service can be created, therefore the guard comes out of
    /// <see cref="MKControlPlusGuardedBleService.Create"/> as an expression variable (<c>out var linkGuard</c>), which stays in
    /// scope in the constructor body.
    /// </remarks>
    /// <param name="name">Display name of the device.</param>
    /// <param name="address">Bluetooth address.</param>
    /// <param name="settings">Stored device settings.</param>
    /// <param name="deviceRepository">Repository that persists the settings.</param>
    /// <param name="bleService">Platform BLE service, wrapped by <see cref="MKControlPlusGuardedBleService"/>.</param>
    /// <param name="channelCount">Number of motor ports of the hub (4 for the MKH4.0, 6 for the MKH6.0).</param>
    /// <param name="time">Time source for all waiting, null (not registered in the container) means the system clock.</param>
    protected MKControlPlusBase(string name, string address, IEnumerable<NamedSetting> settings, IDeviceRepository deviceRepository, IBluetoothLEService bleService, int channelCount, TimeProvider? time = null)
        : base(name, address, deviceRepository, MKControlPlusGuardedBleService.Create(bleService, out var linkGuard))
    {
        ChannelCount = channelCount;
        _linkGuard = linkGuard;
        _time = time ?? TimeProvider.System;
        _platformBle = bleService;

        // the rules belong to the last port of the hub (the MKH6.0 firmware rule found on port F)
        if (UsesPositionRules)
        {
            _positionRules = new MKControlPlusPositionRules(_time, channelCount, channelCount - 1);
        }

        // register the device settings (stored values are taken over) and take the first settings snapshot
        RegisterSettings(settings);
        _config = MKControlPlusConfig.FromSettings(CurrentSettings, ChannelCount);
        _lastSentFlags = _config.ChannelFlags;

        // size all per-channel buffers
        _outputValues = new OutputValuesGroup<int>(ChannelCount);
        _servoTargets = new OutputValuesGroup<int>(ChannelCount);
        _centerPositions = new int[ChannelCount];
        _currentTargets = new int[ChannelCount];
        _servoReady = new bool[ChannelCount];

        // default configuration (normal motors) until a connection delivers the real channel configuration,
        // ChannelConfiguration is a value type, so "default" is used for "no configuration"
        for (int channel = 0; channel < ChannelCount; channel++)
        {
            _channelConfigs.Set(channel, ChannelConfig.From(default));
        }
    }

    /// <summary>
    /// Registers all device settings with their defaults. Values are bool, <see cref="Percent"/> or
    /// the <see cref="MKControlPlusMotorType"/> enum (the settings page lists the enum member names). The names are also the keys
    /// of the translations (one set of translations per port letter A..F).
    /// </summary>
    /// <param name="settings">Stored settings whose values are taken over.</param>
    private void RegisterSettings(IEnumerable<NamedSetting> settings)
    {
        SetSettingValue(MKControlPlusConfig.StallProtectionName, settings, MKControlPlusConfig.DefaultStallProtection);
        SetSettingValue<Percent>(MKControlPlusConfig.MoveSpeedName, settings, MKControlPlusConfig.DefaultMoveSpeedPercent);

        SetSettingValue(MKControlPlusConfig.MotorStrengthEnabledName, settings, MKControlPlusConfig.MotorStrengthGroupName, MKControlPlusConfig.DefaultMotorStrengthEnabled);
        SetSettingValue<Percent>(MKControlPlusConfig.MotorStrengthName, settings, MKControlPlusConfig.MotorStrengthGroupName, MKControlPlusConfig.DefaultMotorStrengthPercent);

        // limits: one group per channel
        for (int channel = 0; channel < ChannelCount; channel++)
        {
            var group = MKControlPlusConfig.LimitGroupName(channel);
            SetSettingValue(MKControlPlusConfig.MotorTypeName(channel), settings, group, MKControlPlusConfig.DefaultMotorType);
            SetSettingValue(MKControlPlusConfig.LimitEnabledName(channel), settings, group, MKControlPlusConfig.DefaultLimitEnabled);
            SetSettingValue<Percent>(MKControlPlusConfig.LimitMaxName(channel), settings, group, MKControlPlusConfig.DefaultLimitPercent);
            SetSettingValue<Percent>(MKControlPlusConfig.LimitMinName(channel), settings, group, MKControlPlusConfig.DefaultLimitPercent);
        }
    }

    /// <summary>
    /// Number of motor ports of the hub (A..D for four ports, A..F for six).
    /// </summary>
    public override int NumberOfChannels => ChannelCount;

    /// <summary>
    /// The first connect never uses the platform auto connect, the module is always connected actively.
    /// </summary>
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
    /// Largest max servo angle in degrees that devices of this class accept, the same for every channel and motor type.
    /// Subclasses with a larger range override it.
    /// </summary>
    protected virtual int MaxServoAngleLimit => ControllerDefaults.DEFAULT_MAX_SERVO_ANGLE_LIMIT;

    /// <inheritdoc />
    public override int GetMaxServoAngleLimit(int channel) => MaxServoAngleLimit;

    /// <summary>
    /// "Auto calibration" does not search for mechanical end stops here.
    /// It defines the current shaft position as center (as base angle), see <see cref="AutoCalibrateOutputAsync"/>.
    /// </summary>
    public override bool CanAutoCalibrateOutput(int channel) => true;

    /// <summary>
    /// Takes over the channel configurations of the creation the same way WirelessProtocolBasedDevice does,
    /// because the base class BluetoothDevice does not pass them on. Then connects, and connects again (up to
    /// <see cref="CONNECT_MAX_ATTEMPTS"/> attempts, see <see cref="ShouldRetryAsync"/>) if the link was lost during the
    /// connect or its setup. A lost attempt never reports "Connected" and never calls <paramref name="onDeviceDisconnected"/>.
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

        // the stop signal of this call: DisconnectAsync cancels it, the loop checks it before every new attempt
        using var retryStop = new CancellationTokenSource();
        lock (_retryStopLock)
        {
            _retryStopCts = retryStop;
        }

        try
        {
            return await ConnectWithRetriesAsync(reconnect, onDeviceDisconnected, channelConfigurations, startOutputProcessing, requestDeviceInformation, token, retryStop.Token).ConfigureAwait(false);
        }
        finally
        {
            // unpublish before the CTS is disposed (by the using), so DisconnectAsync never sees a disposed one
            lock (_retryStopLock)
            {
                _retryStopCts = null;
            }

            // released on every path: success, failure, cancel and exception. DisconnectAsync never takes the gate.
            _connectGate.Release();
        }
    }

    /// <summary>
    /// The connect loop, only called by <see cref="ConnectAsync"/> while it holds the connect gate.
    /// </summary>
    /// <param name="reconnect">Passed to the base class.</param>
    /// <param name="onDeviceDisconnected">Called when an established connection is lost.</param>
    /// <param name="channelConfigurations">Channel setup of the creation.</param>
    /// <param name="startOutputProcessing">True to start the output loop after connecting.</param>
    /// <param name="requestDeviceInformation">True to read the firmware version.</param>
    /// <param name="token">Cancellation token of the caller.</param>
    /// <param name="retryStop">Cancelled by DisconnectAsync: no pause and no new attempt after it.</param>
    /// <returns>The result of the last attempt, or Canceled if a disconnect stopped the retries.</returns>
    private async Task<DeviceConnectionResult> ConnectWithRetriesAsync(
        bool reconnect,
        Action<Device> onDeviceDisconnected,
        IEnumerable<ChannelConfiguration> channelConfigurations,
        bool startOutputProcessing,
        bool requestDeviceInformation,
        CancellationToken token,
        CancellationToken retryStop)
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
        for (int channel = 0; channel < ChannelCount; channel++)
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

            // a disconnect that came during the attempt: no further attempt
            if (retryStop.IsCancellationRequested)
            {
                return DeviceConnectionResult.Canceled;
            }

            if (!await ShouldRetryAsync(attempt, attemptNumber, _time.GetElapsedTime(startTime)).ConfigureAwait(false))
            {
                // a cancellation by the deadline or by the lost link is an error for the caller, not a cancel
                return result == DeviceConnectionResult.Canceled ? DeviceConnectionResult.Error : result;
            }

            try
            {
                // the pause ends early (and the loop with it) on a cancel of the caller or a disconnect
                using var pauseCts = CancellationTokenSource.CreateLinkedTokenSource(token, retryStop);
                await Task.Delay(CONNECT_RETRY_PAUSE, _time, pauseCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return DeviceConnectionResult.Canceled;
            }
        }
    }

    /// <summary>
    /// Stops the retry loop of a running connect call (also while it sleeps in the retry pause, where the device is
    /// already Disconnected and the base class would do nothing), then disconnects like the base class.
    /// Never takes the connect gate, so it cannot deadlock with a running connect.
    /// </summary>
    public override async Task DisconnectAsync()
    {
        CancellationTokenSource? retryStop;
        lock (_retryStopLock)
        {
            retryStop = _retryStopCts;
        }

        try
        {
            // the CTS is only disposed after it was unpublished; a race with that dispose is harmless
            retryStop?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // the connect call has ended meanwhile, nothing left to stop
        }

        await base.DisconnectAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// A new attempt is only made if attempts are left, there is still time and the link was lost: either it was
    /// reported during the connect setup, or the platform connect ended without services within
    /// <see cref="CONNECT_EARLY_FAILURE_LIMIT"/> (the platforms swallow the loss inside the connect) while Bluetooth
    /// is on. A slow failure (hub not there, timeout), a hub that does not answer on a working link and a switched
    /// off Bluetooth are not retried.
    /// </summary>
    /// <param name="attempt">The attempt that just failed.</param>
    /// <param name="attemptNumber">Number of that attempt, starting at 1.</param>
    /// <param name="elapsed">Time since the first attempt began.</param>
    /// <returns>True if another attempt should be made.</returns>
    private async Task<bool> ShouldRetryAsync(MKControlPlusConnectAttempt attempt, int attemptNumber, TimeSpan elapsed)
    {
        if (attemptNumber >= CONNECT_MAX_ATTEMPTS || elapsed >= CONNECT_RETRY_START_LIMIT)
        {
            return false;
        }

        // the loss was reported during the setup
        if (attempt.LinkLost)
        {
            return true;
        }

        // the loss was swallowed by the platform connect: a fast failure, unless Bluetooth is off
        return attempt.ConnectFailedWithin(CONNECT_EARLY_FAILURE_LIMIT)
            && await _platformBle.IsBluetoothOnAsync().ConfigureAwait(false);
    }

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
    /// <param name="baseAngle">Base angle in whole degrees (-180..180).</param>
    /// <returns>The slider value -1..1.</returns>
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
    /// <param name="channel">Channel index (0 = A ... ChannelCount - 1).</param>
    /// <param name="value">Requested value -1..1.</param>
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

        // angle relative to the center, never larger than the configured max servo angle;
        // computed in double, so that angles of many turns keep their precision; for angles up to 180 degrees the
        // exact product can differ from the former float product by one encoder unit (0.0006 degrees), accepted
        var angle = (double)value * GetMaxServoAngle(channel);
        var target = _centerPositions[channel] + AngleToPosition(channel, angle);

        // the group detects whether the target changed and schedules the transmission
        _currentTargets[channel] = target;
        _servoTargets.SetOutput(channel, target);
    }

    /// <summary>
    /// True if the channel is configured as servo (position control with encoder).
    /// </summary>
    /// <param name="channel">Channel index (0 = A ... ChannelCount - 1).</param>
    private bool IsServoChannel(int channel) => _channelConfigs.Get(channel).OutputType == ChannelOutputType.ServoMotor;

    /// <summary>
    /// Max servo angle of the channel in degrees, falls back to the default if none is configured
    /// (same logic as in WirelessProtocolBasedDevice) and never exceeds the limit of the device,
    /// so a creation made for a device with a larger range can not drive this one further than it may go.
    /// </summary>
    /// <param name="channel">Channel index (0 = A ... ChannelCount - 1).</param>
    /// <returns>Max servo angle in degrees.</returns>
    private int GetMaxServoAngle(int channel)
    {
        var maxServoAngle = _channelConfigs.Get(channel).MaxServoAngle;
        return maxServoAngle > 0 ? Math.Min(maxServoAngle, MaxServoAngleLimit) : DEFAULT_MAX_SERVO_ANGLE;
    }

    /// <summary>
    /// True if at least one channel is configured as servo.
    /// </summary>
    private bool HasServoChannels()
    {
        for (int channel = 0; channel < ChannelCount; channel++)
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
    /// The result is limited to +/- <see cref="int.MaxValue"/>, so that a larger angle than any device allows can
    /// never wrap around to a target in the opposite direction.
    /// </summary>
    /// <param name="channel">Channel index (0 = A ... ChannelCount - 1).</param>
    /// <param name="angle">Angle in degrees.</param>
    /// <returns>Position in module counter units.</returns>
    internal int AngleToPosition(int channel, double angle)
        => (int)Math.Clamp(Math.Round(angle * _config.UnitsPerDegree(channel)), -(double)int.MaxValue, int.MaxValue);

    /// <summary>
    /// Makes the given base angle the center of a servo channel and moves the motor there.
    /// The base angle is relative to the current zero of the (volatile) module counter.
    /// Returns true if the module confirmed that the position was reached.
    /// </summary>
    /// <param name="channel">Channel index (0 = A ... ChannelCount - 1).</param>
    /// <param name="baseAngle">Base angle in degrees, relative to the zero of the module counter.</param>
    /// <param name="timeout">Max time to wait for "position reached".</param>
    /// <param name="token">Cancellation token.</param>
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
        var targets = new int?[ChannelCount];
        targets[channel] = center;

        return await SendPositionAsync(targets, _config.MoveSpeed, true, timeout, token).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------------------------------
    // BLE services and notifications
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// Looks up service AE3A with its characteristics AE3B (write without response) and AE3C (notify) and subscribes
    /// to the notifications of AE3C. A subscription that fails on a dead link ends the attempt at once.
    /// </summary>
    /// <param name="services">GATT services found on the module.</param>
    /// <param name="token">Cancellation token of the connect attempt.</param>
    /// <returns>True if both characteristics exist (and a failed subscription is not a link loss).</returns>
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

    /// <summary>
    /// Receives the BLE notifications. Only characteristic AE3C is used: its packets are collected until the closing 'W',
    /// every complete message is handled (see <see cref="HandleMessage"/>) and acknowledged.
    /// </summary>
    /// <param name="characteristicGuid">UUID of the characteristic that sent the notification.</param>
    /// <param name="data">Raw ASCII bytes of one packet; a message can span several packets and a packet several messages.</param>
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
    /// <param name="message">One complete message, 'T' ... 'W'.</param>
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

    /// <summary>
    /// Init sequence after the BLE connect: clears everything left from an earlier connection, waits for the first
    /// answer of the module, requests version/status, applies the device settings, optionally reads the device
    /// information and moves servo channels to their base angle. Failures other than a cancel are swallowed on
    /// purpose, the connection stays usable; a link loss is detected by the final check.
    /// </summary>
    /// <param name="requestDeviceInformation">True to read the firmware version into the device info.</param>
    /// <param name="token">Cancellation token of the connect attempt.</param>
    /// <returns>False if the module never answered or the link was lost during the setup.</returns>
    protected override async Task<bool> AfterConnectSetupAsync(bool requestDeviceInformation, CancellationToken token)
    {
        try
        {
            // forget everything left over from an earlier connection
            _positionRules?.Reset();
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
            for (int channel = 0; channel < ChannelCount; channel++)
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
    /// <param name="config">Configuration snapshot to send.</param>
    /// <param name="token">Cancellation token.</param>
    private async Task ApplyConfigOnConnectAsync(MKControlPlusConfig config, CancellationToken token)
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
        var newConfig = MKControlPlusConfig.FromSettings(CurrentSettings, ChannelCount);
        var oldConfig = Interlocked.Exchange(ref _config, newConfig);

        if (DeviceState != DeviceState.Connected || _bleDevice is null || _characteristic_AE3B_Write_No_Response is null)
        {
            return;
        }

        var changes = MKControlPlusConfig.GetChanges(oldConfig, newConfig);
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
    /// <param name="token">Cancellation token.</param>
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
    /// <param name="payload">Six hex digits of the T00EW response.</param>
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
    /// <param name="command">Command digit.</param>
    /// <param name="payload">Payload text, its length goes into the header.</param>
    /// <returns>The complete message.</returns>
    internal static string BuildMessage(char command, string payload = "")
        => $"T{payload.Length:X2}{command}{payload}W";

    /// <summary>
    /// Formats the speed of one channel as one flag digit followed by 4 hex digits.
    /// </summary>
    /// <param name="value">Speed -0x7FFF..0x7FFF, negative values run backwards.</param>
    /// <param name="flag">Leading flag digit, see MKControlPlusConfig.LimitEnabledFlag.</param>
    /// <returns>Flag digit plus 4 hex digits.</returns>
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
    /// <param name="targets">Target position per channel in counter units, null for an idle channel.</param>
    /// <param name="speed">Move speed 0..1.</param>
    /// <param name="fullSpeedChannel">Channel whose speed magnitude is forced to 0x7FFF (direction bit as usual), null = none.
    /// Used for the field of the last port in the pre-telegram, see <see cref="SendRuledPositionAsync"/>.</param>
    /// <returns>The payload, or null if no channel has a target.</returns>
    internal static string? BuildPositionPayload(int?[] targets, float speed, int? fullSpeedChannel = null)
    {
        // speed 0..1 scaled to 0..0x7FFF
        var configuredSpeedValue = (int)(Math.Clamp(Math.Abs(speed), 0f, 1f) * 0x7FFF);

        var payload = new StringBuilder();
        var hasTarget = false;

        for (int channel = 0; channel < targets.Length; channel++)
        {
            if (targets[channel] is int target)
            {
                hasTarget = true;
                var speedValue = channel == fullSpeedChannel ? 0x7FFF : configuredSpeedValue;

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
    /// <param name="values">Speed per channel, -0x7FFF..0x7FFF.</param>
    /// <param name="flags">Flag digit per channel.</param>
    /// <returns>The payload text.</returns>
    internal static string BuildSpeedPayload(ReadOnlySpan<int> values, ReadOnlySpan<char> flags)
    {
        var payload = new StringBuilder(values.Length * 5);
        for (int channel = 0; channel < values.Length; channel++)
        {
            payload.Append(FormatSpeed(values[channel], channel < flags.Length ? flags[channel] : MKControlPlusConfig.LimitDisabledFlag));
        }

        return payload.ToString();
    }

    /// <summary>
    /// Builds the speed message (T144) of all channels with the given flag digits.
    /// Takes a span, so it can be called directly with the values returned by the output group.
    /// </summary>
    /// <param name="values">Speed per channel, -0x7FFF..0x7FFF.</param>
    /// <param name="flags">Flag digit per channel.</param>
    private static string BuildSpeedMessage(ReadOnlySpan<int> values, ImmutableArray<char> flags)
        => BuildMessage('4', BuildSpeedPayload(values, flags.AsSpan()));

    /// <summary>
    /// Builds the stall protection message (T01F1W = on, T01F0W = off).
    /// </summary>
    /// <param name="enabled">True to switch the stall protection on.</param>
    internal static string BuildStallProtectionMessage(bool enabled) => BuildMessage('F', enabled ? "1" : "0");

    /// <summary>
    /// Builds the motor strength message (T02bXXW), XX = strength 0..100 % as 2 hex digits (00..64).
    /// Values outside the range are clamped.
    /// </summary>
    /// <param name="percent">Motor strength 0..100 percent.</param>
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
    /// <param name="value">Limit in encoder units.</param>
    private static string FormatLimit(int value)
    {
        var magnitude = Math.Abs((long)value);
        if (magnitude < MKControlPlusConfig.MinLimitUnits)
        {
            return "+00000000";
        }

        return (value >= 0 ? '+' : '-') + magnitude.ToString("X8");
    }

    /// <summary>
    /// Command of the response to a request: 0x7X for request X (the digit is case-sensitive, e.g. 7b for b).
    /// </summary>
    /// <param name="command">Command digit of the request.</param>
    internal static string GetResponseCommand(char command) => "7" + command;

    /// <summary>
    /// Builds the message that announces the end of the session (T002W). The module does not answer it.
    /// </summary>
    internal static string BuildDisconnectMessage() => BuildMessage('2');

    /// <summary>
    /// Writes a complete message, split into packets of at most 20 characters.
    /// </summary>
    /// <param name="message">Complete message text, 'T' ... 'W'.</param>
    /// <param name="token">Cancels the write while waiting for the write lock and before the first packet; a message
    /// that was started is completed (within <see cref="MESSAGE_COMPLETION_TIMEOUT"/>) even if the token is cancelled.</param>
    /// <returns>True if all packets were written.</returns>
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

            // the cancel of the caller counts before the first packet only (see MESSAGE_COMPLETION_TIMEOUT)
            token.ThrowIfCancellationRequested();
            using var completion = new CancellationTokenSource(MESSAGE_COMPLETION_TIMEOUT);

            for (int offset = 0; offset < bytes.Length; offset += MAX_PACKET_LENGTH)
            {
                var chunk = bytes.AsSpan(offset, Math.Min(MAX_PACKET_LENGTH, bytes.Length - offset)).ToArray();
                if (!await WritePacketAsync(bleDevice, characteristic, chunk, completion.Token).ConfigureAwait(false))
                {
                    TraceWriteFailure(message, offset, bytes.Length);
                    return false;
                }
            }

            TraceWriteRecovered();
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
    /// Writes one packet. A refused write is repeated a few times, because a message whose later packet is
    /// missing is a torn message that the module has to resynchronise on.
    /// </summary>
    /// <param name="bleDevice">Connection to write to.</param>
    /// <param name="characteristic">Write characteristic.</param>
    /// <param name="packet">At most <see cref="MAX_PACKET_LENGTH"/> bytes.</param>
    /// <param name="token">Cancels the write.</param>
    /// <returns>True if one of the attempts was accepted.</returns>
    private static async Task<bool> WritePacketAsync(IBluetoothLEDevice bleDevice, IGattCharacteristic characteristic, byte[] packet, CancellationToken token)
    {
        for (int attempt = 1; attempt <= PACKET_MAX_ATTEMPTS; attempt++)
        {
            if (await bleDevice.WriteNoResponseAsync(characteristic, packet, token).ConfigureAwait(false))
            {
                return true;
            }

            // a lost link is not retried, the caller reports the failure
            if (bleDevice.State != BluetoothLEDeviceState.Connected)
            {
                return false;
            }

            // no pause after the last attempt
            if (attempt < PACKET_MAX_ATTEMPTS)
            {
                await Task.Delay(PACKET_RETRY_DELAY, token).ConfigureAwait(false);
            }
        }

        return false;
    }

    /// <summary>
    /// Release trace of a failed message write. Only the first failure of a streak is traced.
    /// </summary>
    /// <param name="message">The message that could not be written completely.</param>
    /// <param name="offset">Offset of the packet that failed (0 = first packet, the message is not torn).</param>
    /// <param name="length">Length of the message.</param>
    private void TraceWriteFailure(string message, int offset, int length)
    {
        if (Interlocked.Increment(ref _writeFailuresInRow) == 1)
        {
            Trace.TraceWarning($"{GetType().Name} {Address}: write failed at offset {offset} of {length} ({PACKET_MAX_ATTEMPTS} attempts), message {message}"
                + (offset > 0 ? " (torn message)" : string.Empty));
        }
    }

    /// <summary>
    /// Release trace of the first successful message write after a streak of failures.
    /// </summary>
    private void TraceWriteRecovered()
    {
        var failures = Interlocked.Exchange(ref _writeFailuresInRow, 0);
        if (failures > 0)
        {
            Trace.TraceInformation($"{GetType().Name} {Address}: writes work again after {failures} failed messages");
        }
    }

    /// <summary>
    /// Sends a position message (T303) the way the hub firmware wants it and, if requested, waits for the answer
    /// "processed" (T027300W, command 73). Hubs without position rules (MKH4.0) get the message exactly as built from
    /// the targets. With rules (MKH6.0) a target of the last port that is not higher than the last one is preceded by
    /// a pre-telegram, and two position messages are kept at least <see cref="MKControlPlusPositionRules.MinThreeGap"/> apart.
    /// </summary>
    /// <param name="targets">Target per channel in counter units, null = idle channel. At least one channel needs a target.</param>
    /// <param name="speed">Move speed 0..1.</param>
    /// <param name="waitFor73">True to wait for the answer of the real message.</param>
    /// <param name="timeout">Max time to wait for the answer (only used if <paramref name="waitFor73"/>).</param>
    /// <param name="token">Cancellation token.</param>
    /// <returns>With <paramref name="waitFor73"/>: true if the answer arrived in time; otherwise true if the message was written.</returns>
    private async Task<bool> SendPositionAsync(int?[] targets, float speed, bool waitFor73, TimeSpan timeout, CancellationToken token)
    {
        var payload = BuildPositionPayload(targets, speed);
        if (payload is null)
        {
            return false;
        }

        // no rules: the plain sequence, byte for byte what was always sent
        if (_positionRules is not { } rules)
        {
            var message = BuildMessage('3', payload);
            if (waitFor73)
            {
                return (await WriteAndAwait73Async(message, timeout, null, token).ConfigureAwait(false)).Answered;
            }

            return await WriteMessageAsync(message, token).ConfigureAwait(false);
        }

        await _positionLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await SendRuledPositionAsync(rules, targets, speed, waitFor73, timeout, token).ConfigureAwait(false);
        }
        finally
        {
            _positionLock.Release();
        }
    }

    /// <summary>
    /// The sequence of <see cref="SendPositionAsync"/> for hubs with position rules: optional pre-telegram, then the
    /// real message. A message only counts for the rules after it was written successfully.
    /// </summary>
    private async Task<bool> SendRuledPositionAsync(MKControlPlusPositionRules rules, int?[] targets, float speed, bool waitFor73, TimeSpan timeout, CancellationToken token)
    {
        var referenceChannel = ChannelCount - 1;
        double UnitsPerDegree(int channel) => _config.UnitsPerDegree(channel);

        if (rules.NeedsPreTelegram(targets, UnitsPerDegree(referenceChannel)))
        {
            // same telegram, last port 5 degrees lower: the hub drops it, but lowers its reference.
            // Its speed field is the full magnitude 0x7FFF (other ports keep the configured speed): the time the hub
            // needs to process a dropped telegram grows with the distance and with a LOWER speed field (finding B),
            // at full speed it is at most about 0.45 s.
            var pre = (int?[])targets.Clone();
            pre[referenceChannel] = MKControlPlusPositionRules.PreTarget(targets[referenceChannel]!.Value, UnitsPerDegree(referenceChannel));

            await WaitForThreeGapAsync(rules, token).ConfigureAwait(false);
            var preMessage = BuildMessage('3', BuildPositionPayload(pre, speed, referenceChannel)!);
            var preResult = await WriteAndAwait73Async(preMessage, PRE_TELEGRAM_ANSWER_TIMEOUT, () => rules.NoteThreeWritten(pre, true, UnitsPerDegree, speed), token).ConfigureAwait(false);
            if (!preResult.Written)
            {
                return false;
            }
        }

        // 200 ms after the last position message; 500 ms after the pre-telegram, counted from its write and NOT
        // shortened by its answer (the answer can come from another port long before the pre-telegram is processed)
        await WaitForThreeGapAsync(rules, token).ConfigureAwait(false);

        var message = BuildMessage('3', BuildPositionPayload(targets, speed)!);
        void NoteReal() => rules.NoteThreeWritten(targets, false, UnitsPerDegree, speed);
        if (waitFor73)
        {
            return (await WriteAndAwait73Async(message, timeout, NoteReal, token).ConfigureAwait(false)).Answered;
        }

        if (!await WriteMessageAsync(message, token).ConfigureAwait(false))
        {
            return false;
        }

        NoteReal();
        return true;
    }

    /// <summary>
    /// Waits until the minimum gap since the last position message has passed.
    /// </summary>
    private async Task WaitForThreeGapAsync(MKControlPlusPositionRules rules, CancellationToken token)
    {
        var remaining = rules.ThreeGapRemaining();
        if (remaining > TimeSpan.Zero)
        {
            await Task.Delay(remaining, _time, token).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Writes a position message (T303) and waits for the "processed" notification (T027300W, command 73).
    /// </summary>
    /// <param name="message">Complete position message (T303).</param>
    /// <param name="timeout">Max time to wait for the notification.</param>
    /// <param name="afterWrite">Called right after the message was written successfully, before the wait (null = nothing).</param>
    /// <param name="token">Cancellation token.</param>
    /// <returns>Whether the message was written, and whether the notification arrived within the timeout.</returns>
    private async Task<(bool Written, bool Answered)> WriteAndAwait73Async(string message, TimeSpan timeout, Action? afterWrite, CancellationToken token)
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
                return (false, false);
            }

            afterWrite?.Invoke();

            var completed = await Task.WhenAny(tcs.Task, Task.Delay(timeout, _time, token)).ConfigureAwait(false);
            return (true, completed == tcs.Task);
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
    /// <param name="command">Request command digit.</param>
    /// <param name="payload">Request payload, may be empty.</param>
    /// <param name="token">Cancellation token.</param>
    /// <returns>The payload of the response, or null if it never arrived.</returns>
    private Task<string?> RequestAsync(char command, string payload, CancellationToken token)
        => RequestAsync(BuildMessage(command, payload), token);

    /// <summary>
    /// Sends a complete request message and repeats it until the matching response arrives.
    /// The command digit of the message is at index 3 ('T' + 2 length digits + command).
    /// A write that fails because the link is gone ends a connect setup at once.
    /// </summary>
    /// <param name="message">Complete request message.</param>
    /// <param name="token">Cancellation token.</param>
    /// <param name="maxAttempts">How often the request is sent before it is given up.</param>
    /// <returns>The payload of the response, or null if it never arrived.</returns>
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
    /// <param name="channelNo">Channel index (0 = A ... ChannelCount - 1).</param>
    /// <param name="speed">Move speed 0..1.</param>
    /// <param name="targetPosition">Target in module counter units.</param>
    /// <param name="token">Cancellation token.</param>
    /// <returns>True if the message was written.</returns>
    internal Task<bool> MoveToPositionAsync(int channelNo, float speed, int targetPosition, CancellationToken token)
    {
        var channelIndex = CheckChannel(channelNo);

        // only the selected channel gets a target, all others are idle
        var targets = new int?[ChannelCount];
        targets[channelIndex] = targetPosition;

        return SendPositionAsync(targets, speed, false, TimeSpan.Zero, token);
    }

    /// <summary>
    /// Reads the current position of one motor (T02AXXW -> T0A7AX+/-PPPPPPPPW).
    /// </summary>
    /// <param name="channelNo">Channel index (0 = A ... ChannelCount - 1).</param>
    /// <param name="token">Cancellation token.</param>
    /// <returns>Position in module counter units, or null if the answer was missing or malformed.</returns>
    internal async Task<int?> GetPositionAsync(int channelNo, CancellationToken token)
    {
        var channelIndex = CheckChannel(channelNo);

        // the motor is selected with a bitmask (bit 0 = A ... bit n-1 = last port) in two hex digits
        var response = await RequestAsync('A', (1 << channelIndex).ToString("X2"), token).ConfigureAwait(false);

        // payload: motor digit (1..ChannelCount), sign, 8 hex digits, e.g. "1-00336153"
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
    /// The all-zero speed message also cancels a running servo move (position message). It is written best effort before
    /// the link is closed; if the link is already gone the write fails and a running servo move runs on to its target.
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

    /// <summary>
    /// Called by the base class after the connection was closed: fails all waiting requests, forgets the servo centers
    /// (they have to be set again after the next connect) and drops the characteristics, which are invalid now.
    /// </summary>
    protected override void BeforeDisconnectCleanup()
    {
        // no response can arrive any more
        lock (_responseLock)
        {
            _pendingRequests.Clear();
        }

        // the centers have to be set again after the next connect, and the hub forgets its position state
        _positionRules?.Reset();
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
    /// the answer is not awaited here (the notification handler only stores it in the last responses), so it does not
    /// interfere with RequestAsync. The write lock keeps its packets apart from other messages.
    /// </summary>
    /// <param name="token">Stops the loop.</param>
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
    /// Puts the buffered outputs into their initial state when the output processing is started (after the connect
    /// setup, before the output loop is created): all speeds are 0 and the first message of the loop is an all-zero
    /// message, the servo channels with a known center hold that center. This is done here and not at the beginning of
    /// <see cref="ProcessOutputsAsync"/>, so a value or servo target that is set right after the connect returned
    /// is not wiped by a loop that has not started yet. Values set before are cleared, as before.
    /// </summary>
    /// <remarks>
    /// The point in time is right for every item: the connect setup is complete (it set <c>_servoReady</c>, the centers and
    /// the targets of the servo channels, and nothing in it sets speed values), and the previous loop has stopped.
    /// The state that only the loop itself uses (<c>_lastSentFlags</c>, <c>_unsentSpeed</c>) is reset in the loop.
    /// </remarks>
    protected override void ResetOutputs()
    {
        // reset all values to 0 and force an initial transmission, the loop starts with an all-zero message
        _outputValues.Initialize();

        // servo channels: hold the center position, the targets set during the connect setup are cleared here
        _servoTargets.Initialize();
        for (int channel = 0; channel < ChannelCount; channel++)
        {
            if (IsServoReady(channel))
            {
                _servoTargets.SetOutput(channel, _centerPositions[channel]);

                // the shaft is driven to the center now, so that is where "center here" has to start from
                _currentTargets[channel] = _centerPositions[channel];
            }
        }
    }

    /// <summary>
    /// Output loop: sends the buffered speed values (T144) and target positions (T303) whenever they changed.
    /// The keep-alive request (T00CW) is not sent here but by <see cref="RunKeepAliveAsync"/>.
    /// The buffers were reset by <see cref="ResetOutputs"/> before the loop was created.
    /// </summary>
    /// <param name="token">Stops the loop.</param>
    protected override async Task ProcessOutputsAsync(CancellationToken token)
    {
        try
        {
            // state of the loop itself: no resend after a flag change, no message left from an earlier loop
            _lastSentFlags = _config.ChannelFlags;
            _unsentSpeed = null;

            // time since the last successful transmission, used for the periodic resend
            var lastSent = Stopwatch.StartNew();

            while (!token.IsCancellationRequested)
            {
                // one settings snapshot per iteration
                var flags = _config.ChannelFlags;

                // The messages are built synchronously BEFORE the await: the spans of the output groups can not
                // live across an await, so only the finished message string is handed to the async write.

                // ---- normal motors: speed values ----
                if (_unsentSpeed is not null)
                {
                    // A message is still waiting (held back by a servo move or a failed write): rebuild it from the
                    // NEWEST values. The group hands out a changed value only a few times and never a value equal to
                    // the committed one, so a stop (0) requested while the message waits would be lost and the
                    // stale value (for example 0.5) would be sent last, the motor would keep running.
                    _unsentSpeed = TryRefreshSpeedMessage(flags, out var newest) ? (newest, flags) : null;
                    if (_unsentSpeed is null)
                    {
                        // the waiting message was superseded (for example a stop), its deferral window ends with it
                        _positionRules?.NoteDeferralAbandoned();
                    }
                }
                else if (TryBuildSpeedMessage(flags, out var speedMessage))
                {
                    _unsentSpeed = (speedMessage, flags);
                }

                if (_unsentSpeed is { } unsent)
                {
                    // the values changed or the previous write failed, so send them (not while a servo move runs)
                    if (DeferSpeedMessage())
                    {
                        // kept in _unsentSpeed, tried again in the next iteration
                    }
                    else if (await SendSpeedMessageAsync(unsent.Message, unsent.Flags, token).ConfigureAwait(false))
                    {
                        // tell the group that these values were applied, so they are not sent again
                        _unsentSpeed = null;
                        _outputValues.Commit();
                        lastSent.Restart();
                    }
                    else
                    {
                        // keep the message for the next iteration (the group would stop handing it out after a few
                        // attempts and the old values would be resent instead) and do not hammer a broken link
                        await Task.Delay(WRITE_FAILURE_PAUSE, token).ConfigureAwait(false);
                    }
                }
                else if (!flags.AsSpan().SequenceEqual(_lastSentFlags.AsSpan()))
                {
                    // the channel flags changed (limit enabled/disabled): send the last values once with the new flags
                    // (null = nothing to resend, so the new flags are just taken over)
                    var resendMessage = BuildResendMessage(flags);
                    if (resendMessage is not null && DeferSpeedMessage())
                    {
                        // a servo move runs, the flag change is tried again in the next iteration
                    }
                    else if (resendMessage is null || await SendSpeedMessageAsync(resendMessage, flags, token).ConfigureAwait(false))
                    {
                        _lastSentFlags = flags;
                        lastSent.Restart();
                    }
                    else
                    {
                        // retried in the next iteration, but not at the loop rate
                        await Task.Delay(WRITE_FAILURE_PAUSE, token).ConfigureAwait(false);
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
                    else if (!DeferSpeedMessage())
                    {
                        // a failed safety-net resend is tried again after the next interval, not every iteration
                        // (a deferred one is tried again in the next iteration, the move estimate ends within 3 s)
                        await SendSpeedMessageAsync(resendMessage, flags, token).ConfigureAwait(false);
                        lastSent.Restart();
                    }
                }

                // ---- servo channels: target positions ----
                // within the gap after the last position message nothing is taken from the group, because every
                // look at a changed target uses up one of its few send attempts
                if (_positionRules is { } rules && rules.ThreeGapRemaining() > TimeSpan.Zero)
                {
                    // the target stays in the group and is sent after the gap
                }
                else if (TryBuildServoMessage(out var servoTargets))
                {
                    // empty = no servo channel is ready, nothing to move (counts as sent)
                    if (servoTargets is null || await SendPositionAsync(servoTargets, _config.MoveSpeed, false, TimeSpan.Zero, token).ConfigureAwait(false))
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
    /// <param name="channel">Channel index (0 = A ... ChannelCount - 1).</param>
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
    /// <param name="flags">Flag digit per channel.</param>
    /// <param name="message">The finished message, empty if there is nothing to send.</param>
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
    /// Builds the speed message (T144) of a pending send from the newest requested values, without using up send
    /// attempts of the group. Returns false if the newest values equal the committed ones, so nothing is left to send.
    /// This is a synchronous method, because the span returned by the group can not be used in an async method.
    /// </summary>
    /// <param name="flags">Flag digit per channel.</param>
    /// <param name="message">The finished message, empty if there is nothing to send.</param>
    private bool TryRefreshSpeedMessage(ImmutableArray<char> flags, out string message)
    {
        if (!_outputValues.TryRefreshValues(out var values))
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
    /// <param name="flags">Flag digit per channel.</param>
    private string? BuildResendMessage(ImmutableArray<char> flags)
    {
        // small fixed-size buffer on the stack, so no array is needed
        Span<int> values = stackalloc int[ChannelCount];
        _outputValues.CopyCommittedValues(values);

        if (HasServoChannels() && !values.ContainsAnyExcept(0))
        {
            return null;
        }

        return BuildSpeedMessage(values, flags);
    }

    /// <summary>
    /// Takes the target positions buffered in the group.
    /// Returns false if there is nothing to send. If it returns true with null targets, the targets changed,
    /// but no servo channel is ready, so there is nothing to move and the targets count as sent.
    /// This is a synchronous method, because the span returned by the group can not be used in an async method.
    /// </summary>
    /// <param name="positions">Target per channel (null = no servo target), or null (see above).</param>
    private bool TryBuildServoMessage(out int?[]? positions)
    {
        positions = null;
        if (!_servoTargets.TryGetValues(out var targets))
        {
            return false;
        }

        // only servo channels with a known center get a target
        var ready = new int?[ChannelCount];
        for (int channel = 0; channel < ChannelCount; channel++)
        {
            ready[channel] = IsServoReady(channel) ? targets[channel] : null;
        }

        // no ready servo channel: nothing to move
        positions = ready.Any(t => t.HasValue) ? ready : null;
        return true;
    }

    /// <summary>
    /// True if a speed message (T4) has to wait because a servo move is running (position rules, see
    /// <see cref="MKControlPlusPositionRules.ShouldDeferFour"/>). Always false for hubs without rules.
    /// Call it only when a speed message is really about to be written.
    /// </summary>
    private bool DeferSpeedMessage() => _positionRules?.ShouldDeferFour() ?? false;

    /// <summary>
    /// Sends a stop message (zero speed) for all channels, best effort with a short timeout.
    /// </summary>
    private Task SendStopAsync()
        => SendBestEffortAsync(BuildSpeedMessage(new int[ChannelCount], _config.ChannelFlags));

    /// <summary>
    /// Writes a message with a short timeout and ignores any failure, used while the connection is closing.
    /// </summary>
    /// <param name="message">Complete message to write.</param>
    private async Task SendBestEffortAsync(string message)
    {
        try
        {
            // the connection may be dying, so do not wait longer than this; it has to be longer than the time a write
            // that is still running may hold the write lock (MESSAGE_COMPLETION_TIMEOUT), or the stop would be skipped
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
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
    /// <param name="message">Finished speed message.</param>
    /// <param name="flags">Flag digit per channel that the message was built with.</param>
    /// <param name="token">Cancellation token.</param>
    /// <returns>True if the message was written.</returns>
    private async Task<bool> SendSpeedMessageAsync(string message, ImmutableArray<char> flags, CancellationToken token)
    {
        if (!await WriteMessageAsync(message, token).ConfigureAwait(false))
        {
            return false;
        }

        _lastSentFlags = flags;

        // the message cancelled every running position move and made the hub reference unknown
        _positionRules?.NoteFourWritten();
        return true;
    }
}
