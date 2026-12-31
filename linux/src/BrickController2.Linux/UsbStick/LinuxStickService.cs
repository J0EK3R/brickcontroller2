// LinuxStickService: owns the connection to the USB advertiser stick on the Linux host (mode, hot plug, tuning, statistics, status).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.PlatformServices.BluetoothLE.UsbStick;
using BrickController2.UI.Services.Preferences;
using Microsoft.Extensions.Logging;

namespace BrickController2.Linux.UsbStick;

/// <summary>
/// What the firmware of the stick reported about itself in its HELLO answer.
/// </summary>
/// <param name="MaxSets">Advertising sets that can run in parallel.</param>
/// <param name="MinIntervalUnits">Smallest interval in 0.625 ms units.</param>
/// <param name="MaxIntervalUnits">Largest interval in 0.625 ms units.</param>
/// <param name="KeepAliveMs">Effective keep-alive timeout: the stick stops advertising when the host is silent for that long.</param>
/// <param name="MaxDataWithFlags">Longest manufacturer data with the AD flags field.</param>
/// <param name="MaxDataNoFlags">Longest manufacturer data without it.</param>
/// <param name="UsableSets">Set ids the host may use: the virtual sets of a 1.3 stick with the virtual set flag, else MaxSets (0 = not filled).</param>
/// <param name="ShaperFlags">HELLO_RSP shaper_flags (bit0 virtual sets, bit1 send feedback), 0 for a stick older than 1.3.</param>
/// <param name="MaxVirtualSets">Set ids the stick accepts with virtual sets on (0 = not reported).</param>
/// <param name="PhysicalSets">Sets that really run continuously (0 = not reported).</param>
public sealed record StickCapabilities(
    int MaxSets,
    int MinIntervalUnits,
    int MaxIntervalUnits,
    int KeepAliveMs,
    int MaxDataWithFlags,
    int MaxDataNoFlags,
    int UsableSets = 0,
    int ShaperFlags = 0,
    int MaxVirtualSets = 0,
    int PhysicalSets = 0);

/// <summary>
/// One stick in the list of the settings page: identity from sysfs plus what is known about its firmware.
/// </summary>
/// <param name="Candidate">Port, by-id name and MAC of the stick.</param>
/// <param name="State">What was found (see <see cref="StickCandidateState"/>).</param>
/// <param name="Firmware">Firmware version when it answered.</param>
/// <param name="Protocol">Protocol version as major.minor when it answered.</param>
/// <param name="Preferred">True when this is the stick the user chose for advertising.</param>
public sealed record StickCandidateInfo(StickCandidate Candidate, StickCandidateState State, string? Firmware, string? Protocol, bool Preferred)
{
    /// <summary>
    /// The stable identity of the stick (its MAC), null when the board reports no USB serial number.
    /// </summary>
    public string? Mac => StickSelection.NormalizeMac(Candidate.Serial);
}

/// <summary>
/// How the stick that carries the advertisements was chosen (so the UI can say it).
/// </summary>
public enum StickChoice
{
    /// <summary>
    /// No stick chosen and at most one is plugged in: nothing to decide.
    /// </summary>
    Automatic,

    /// <summary>
    /// The user chose a stick and it is plugged in.
    /// </summary>
    Pinned,

    /// <summary>
    /// The user chose a stick that is not plugged in: the host does not use any other stick.
    /// </summary>
    PinnedMissing,

    /// <summary>
    /// No stick chosen and several are plugged in: the one with the lowest MAC is used.
    /// </summary>
    AutomaticMultiple,
}

/// <summary>
/// One consistent description of the stick for the web settings, the MCP tool and the status page.
/// </summary>
/// <param name="Mode">The setting.</param>
/// <param name="State">not_found, connected, idle, lost or incompatible.</param>
/// <param name="Port">Device node of the stick when known.</param>
/// <param name="ById">Name of its link in /dev/serial/by-id when known.</param>
/// <param name="Firmware">Firmware version.</param>
/// <param name="Protocol">Protocol version as major.minor.</param>
/// <param name="DeviceId">Bluetooth address of the stick.</param>
/// <param name="Capabilities">Limits of the firmware, null while no stick answered.</param>
/// <param name="Sets">Sets in use (devices and test sets).</param>
/// <param name="Candidates">Serial devices with the USB identity of the stick that exist now.</param>
/// <param name="Sticks">The same sticks with what is known about their firmware.</param>
/// <param name="PreferredId">MAC of the stick chosen for advertising, null when none.</param>
/// <param name="Choice">How the stick for advertising is chosen.</param>
/// <param name="ChosenId">MAC of the stick the host would use (the preferred one or the lowest MAC), null when none.</param>
/// <param name="SetsInUse">Advertising sets leased now (devices and test sets).</param>
/// <param name="SetsTotal">Advertising sets the stick offers to the host (0 while no stick answered).</param>
/// <param name="Full">True when a stick is connected and every set is leased: the next device gets no set.</param>
/// <param name="DevicesWithoutSlot">Requests for a set that were refused because the stick was full, since a set was released last
/// (one device that retries counts every time). With the mode Auto the device then runs on the kernel advertiser, with Only it
/// gets no advertiser.</param>
/// <param name="KernelAdvertisers">Advertisers that run on the kernel advertiser right now, whatever the reason (a full stick, no
/// stick, mode Off). It is a live count: it follows connect, disconnect, mode changes and the loss of the stick. The devices of
/// one type share one advertiser, so this counts advertisers, not devices.</param>
public sealed record StickStatusSnapshot(
    LinuxUsbAdvertiserMode Mode,
    string State,
    string? Port,
    string? ById,
    string? Firmware,
    string? Protocol,
    string? DeviceId,
    StickCapabilities? Capabilities,
    IReadOnlyList<StickSetInfo> Sets,
    IReadOnlyList<StickCandidate> Candidates,
    IReadOnlyList<StickCandidateInfo>? Sticks = null,
    string? PreferredId = null,
    StickChoice Choice = StickChoice.Automatic,
    string? ChosenId = null,
    int SetsInUse = 0,
    int SetsTotal = 0,
    bool Full = false,
    int DevicesWithoutSlot = 0,
    int KernelAdvertisers = 0);

/// <summary>
/// What the stick answered to a status request (PONG).
/// </summary>
/// <param name="Advertising">True when at least one set runs.</param>
/// <param name="ActiveMask">Bit n set = set n runs.</param>
/// <param name="ParseErrors">Frames the stick could not parse since its session started.</param>
/// <param name="UptimeMs">Milliseconds since the stick booted.</param>
public sealed record StickSample(bool Advertising, int ActiveMask, int ParseErrors, long UptimeMs);

/// <summary>
/// The stick part of the Linux host. It
/// <list type="bullet">
/// <item>keeps the setting <c>UsbAdvertiser</c> (Off, Auto, Only; default Off),</item>
/// <item>owns the shared <see cref="UsbStickConnection"/> (protocol, keep-alive, resume after unplugging), which is compiled in from the
/// Windows block, and finds the stick again after it was plugged in (a poll of the sysfs listing once per second while the mode is not Off),</item>
/// <item>keeps the port open while the mode is not Off, so that no port is opened and closed over and over (every open can raise DTR / RTS),</item>
/// <item>hands out sets to the advertising devices and keeps the tuning, the statistics and the status.</item>
/// </list>
/// With the mode Off nothing is opened by this class on its own; only an explicit request (an MCP tool) connects, and the connection
/// closes again after its idle time.
/// </summary>
public sealed class LinuxStickService : IDisposable
{
    // After this many polls without a change an unanswered candidate is probed again (the chip may still be booting).
    private const int RetryTicks = 5;

    // Default of the longest time a device creation waits for the probe of the stick (device creation is synchronous in BrickController2).
    private static readonly TimeSpan DefaultCreateProbeTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Name of the preference that stores the stick chosen for advertising (MAC; empty = none).
    /// </summary>
    public const string PreferredIdKey = "UsbStickPreferredId";

    private readonly IStickLocator _locator;
    private readonly IStickDirectory? _directory;
    private readonly StickProbe? _probe;
    private readonly Dictionary<string, StickProbeResult> _probed = new(StringComparer.Ordinal);
    private readonly IPreferencesService _preferences;
    private readonly StickTuningStore _tuningStore;
    private readonly ILoggerFactory _loggers;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _createProbeTimeout;
    private readonly object _lock = new();
    private readonly List<LinuxStickAdvertiserDevice> _devices = new();
    private UsbStickConnection _connection;
    private StickTuning _tuning;
    private CancellationTokenSource? _loop;
    private string[] _lastProbed = [];
    private int _ticksSinceProbe = RetryTicks;
    private UsbStickState _lastState = UsbStickState.NotFound;
    private int _exclusive;
    private bool _disposed;

    /// <summary>
    /// Creates the service. Nothing is opened and no task is started.
    /// </summary>
    /// <param name="locator">Finds the serial devices of the stick (sysfs on a real host).</param>
    /// <param name="preferences">Preferences of the host (setting and tuning).</param>
    /// <param name="loggers">Logger factory.</param>
    /// <param name="clock">Clock of the connection (tests pass a fake clock).</param>
    /// <param name="delay">Waits between two polls (tests pass a fake that does not sleep).</param>
    /// <param name="pollInterval">Time between two polls; default one second.</param>
    /// <param name="createProbeTimeout">Longest wait of a device creation for the probe of the stick; default one second (tests on a loaded machine pass more).</param>
    public LinuxStickService(
        IStickLocator locator,
        IPreferencesService preferences,
        ILoggerFactory loggers,
        TimeProvider? clock = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        TimeSpan? pollInterval = null,
        TimeSpan? createProbeTimeout = null)
    {
        _locator = locator;
        _directory = locator as IStickDirectory;
        _probe = _directory is null ? null : new StickProbe(_directory, loggers);
        _preferences = preferences;
        _tuningStore = new StickTuningStore(preferences);
        _loggers = loggers;
        _logger = loggers.CreateLogger<LinuxStickService>();
        _clock = clock ?? TimeProvider.System;
        _delay = delay ?? Task.Delay;
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(1);
        _createProbeTimeout = createProbeTimeout ?? DefaultCreateProbeTimeout;
        _tuning = _tuningStore.Load();
        _connection = CreateConnection();
        TestAdvertiser = new StickTestAdvertiser(this);
    }

    /// <summary>
    /// Raised (on any thread) when the mode, the state of the stick, the sets or the tuning changed.
    /// </summary>
    public event EventHandler? Changed;

    /// <summary>
    /// Host side counters and latencies.
    /// </summary>
    public StickStatistics Statistics { get; } = new();

    /// <summary>
    /// Runs the test advertisements of the MCP tool (independent of the devices of the host).
    /// </summary>
    public StickTestAdvertiser TestAdvertiser { get; }

    /// <summary>
    /// The shared connection. A different object after <see cref="ReplaceConnectionAsync"/> (a flash), so do not keep it.
    /// </summary>
    internal UsbStickConnection Connection
    {
        get
        {
            lock (_lock)
            {
                return _connection;
            }
        }
    }

    /// <summary>
    /// The setting. A change is stored, starts or stops the hot plug poll and applies to devices created afterwards.
    /// </summary>
    public LinuxUsbAdvertiserMode Mode
    {
        get => ReadMode();
        set
        {
            if (Mode == value)
            {
                return;
            }

            _preferences.Set(LinuxUsbAdvertiserModes.PreferenceKey, value);
            _logger.LogInformation("USB advertiser mode set to {Mode}", value);
            if (value == LinuxUsbAdvertiserMode.Off)
            {
                StopPolling();
                // the poll no longer restarts the idle timer: make sure one runs, so the stick is released when nobody uses it
                ArmIdleCloseInBackground();
            }
            else
            {
                StartPolling();
            }

            RaiseChanged();
        }
    }

    /// <summary>
    /// The tuning overrides that apply to every set a device starts.
    /// </summary>
    public StickTuning Tuning
    {
        get
        {
            lock (_lock)
            {
                return _tuning;
            }
        }
    }

    /// <summary>
    /// Number of sets held by the devices of the host (not by test advertisements).
    /// </summary>
    public int DeviceCount
    {
        get
        {
            lock (_lock)
            {
                return _devices.Count;
            }
        }
    }

    /// <summary>
    /// True while a stick is connected (a session is open).
    /// </summary>
    public bool IsConnected => Connection.IsConnected;

    /// <summary>
    /// Starts the hot plug poll when the mode asks for the stick. Called once when the host starts.
    /// </summary>
    public void Start()
    {
        if (Mode != LinuxUsbAdvertiserMode.Off)
        {
            StartPolling();
        }
    }

    /// <summary>
    /// Takes the stick away from everybody else while it is flashed: the hot plug poll, the creation of devices and
    /// <see cref="EnsureConnectedAsync"/> leave the port alone until the returned handle is disposed.
    /// </summary>
    internal IDisposable BeginExclusive()
    {
        Interlocked.Increment(ref _exclusive);
        return new ExclusiveHandle(this);
    }

    /// <summary>
    /// True while the stick is flashed.
    /// </summary>
    public bool IsExclusive => Volatile.Read(ref _exclusive) > 0;

    /// <summary>
    /// Stops the poll, stops the sets of the host on the stick and closes the connection. Called when the host ends.
    /// </summary>
    public async Task ShutdownAsync()
    {
        StopPolling();
        await TestAdvertiser.StopAllAsync().ConfigureAwait(false);
        await StopAllOnStickAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Makes sure a session is open and probes when none is (an explicit request: it also works with the mode Off).
    /// </summary>
    /// <param name="forceProbe">Ignore the memory of an earlier failed probe.</param>
    /// <param name="cancellationToken">Cancels the probe.</param>
    /// <returns>True when a session is open afterwards.</returns>
    public async Task<bool> EnsureConnectedAsync(bool forceProbe, CancellationToken cancellationToken = default)
    {
        if (IsExclusive)
        {
            return false;
        }

        var connection = Connection;
        if (connection.IsConnected)
        {
            return await connection.TryConnectAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        var connected = connection.Status.State == UsbStickState.Lost
            ? await connection.ProbeAfterArrivalAsync(cancellationToken).ConfigureAwait(false)
            : await connection.TryConnectAsync(forceProbe, cancellationToken).ConfigureAwait(false);
        if (connected)
        {
            await ArmIdleCloseAsync(connection, cancellationToken).ConfigureAwait(false);
        }

        return connected;
    }

    /// <summary>
    /// Starts the idle timer of a connection that was just opened without a set. The shared connection arms that timer only when a
    /// lease, link or scan ends or when it is called again while connected, so a bare connect (a status probe, the choice of the stick,
    /// a reset, the reconnect after a flash) would hold the port for ever when no one calls again. A call while connected restarts the
    /// timer and does nothing while a set is in use, so the stick is released a few seconds later when nobody needs it.
    /// </summary>
    /// <param name="connection">The connection that just connected.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    private async Task ArmIdleCloseAsync(UsbStickConnection connection, CancellationToken cancellationToken)
    {
        if (IsExclusive)
        {
            // the stick is being flashed: the port must not be touched
            return;
        }

        var wasConnected = connection.IsConnected;
        if (await connection.TryConnectAsync(cancellationToken: cancellationToken).ConfigureAwait(false) && !wasConnected)
        {
            // the idle close fired just before the call, so the call only reconnected (a connect arms no timer): ask once more
            await connection.TryConnectAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Arms the idle timer of an open connection without waiting for it (the mode setter is synchronous).
    /// </summary>
    private void ArmIdleCloseInBackground()
    {
        var connection = Connection;
        if (!connection.IsConnected || IsExclusive)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await ArmIdleCloseAsync(connection, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug("USB stick: the idle close could not be armed: {Message}", ex.Message);
            }
        });
    }

    /// <summary>
    /// True when a stick is connected and every one of its sets is leased.
    /// </summary>
    public bool IsFull => Connection.IsFull;

    private int _kernelAdvertisers;

    /// <summary>
    /// Advertisers that run on the kernel advertiser right now (see <see cref="StickStatusSnapshot.KernelAdvertisers"/>).
    /// </summary>
    public int KernelAdvertisers => Volatile.Read(ref _kernelAdvertisers);

    /// <summary>
    /// Counts one more advertiser on the kernel advertiser until the returned lease is disposed (exactly once, a second dispose
    /// does nothing). The count is independent of the stick, so a mode change, a lost stick or a reconnect cannot make it drift.
    /// </summary>
    public IDisposable TrackKernelAdvertiser()
    {
        Interlocked.Increment(ref _kernelAdvertisers);
        return new KernelAdvertiserLease(this);
    }

    /// <summary>
    /// The lease of one kernel advertiser; disposing it takes the advertiser out of the count once.
    /// </summary>
    private sealed class KernelAdvertiserLease(LinuxStickService owner) : IDisposable
    {
        private int _released;

        /// <inheritdoc />
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                Interlocked.Decrement(ref owner._kernelAdvertisers);
            }
        }
    }

    /// <summary>
    /// Reserves a set of the stick and wraps it into an advertiser device; null when no stick is connected (a short probe is
    /// tried first) or all sets are in use. The caller decides what happens then (kernel advertiser or nothing).
    /// </summary>
    public IBluetoothLEAdvertiserDevice? TryCreateAdvertiserDevice()
    {
        var connection = Connection;
        if (IsExclusive || (!connection.IsConnected && !ProbeBlocking(connection)))
        {
            return null;
        }

        // A refusal because every set is leased is logged (Warning, rate limited) and counted by the connection itself.
        var lease = connection.TryAcquireLease();
        if (lease is null)
        {
            return null;
        }

        var device = new LinuxStickAdvertiserDevice(lease, () => Tuning, Statistics, Release, _loggers.CreateLogger<LinuxStickAdvertiserDevice>());
        lock (_lock)
        {
            _devices.Add(device);
        }

        _logger.LogInformation("Advertising through USB stick set {SetId}", lease.SetId);
        RaiseChanged();
        return device;
    }

    /// <summary>
    /// Changes the tuning and stores it.
    /// </summary>
    /// <param name="tuning">The new overrides.</param>
    /// <param name="persist">True to keep them over a restart.</param>
    /// <returns>A message when the values are not valid (nothing was changed), otherwise null.</returns>
    public string? SetTuning(StickTuning tuning, bool persist)
    {
        var problem = tuning.Validate(Connection.Info);
        if (problem is not null)
        {
            return problem;
        }

        lock (_lock)
        {
            _tuning = tuning;
        }

        if (persist)
        {
            _tuningStore.Save(tuning);
        }

        RaiseChanged();
        return null;
    }

    /// <summary>
    /// Stops and starts every running device set so that a new interval or TX power takes effect.
    /// </summary>
    /// <returns>Number of sets that were restarted.</returns>
    public async Task<int> RestartDevicesAsync()
    {
        LinuxStickAdvertiserDevice[] devices;
        lock (_lock)
        {
            devices = _devices.ToArray();
        }

        foreach (var device in devices)
        {
            await device.RestartAsync().ConfigureAwait(false);
        }

        RaiseChanged();
        return devices.Length;
    }

    /// <summary>
    /// Asks the stick for its status with a PING (the answer is the PONG): which sets run, parse errors, uptime.
    /// </summary>
    /// <returns>The answer, or null when no stick is connected or it did not answer.</returns>
    public async Task<StickSample?> SampleAsync()
    {
        try
        {
            var frame = await Connection.RequestOnceAsync(StickProtocol.TypePing, [], TimeSpan.FromMilliseconds(500), CancellationToken.None).ConfigureAwait(false);
            if (!StickResponseDecoder.TryDecodePong(frame, out var pong))
            {
                return null;
            }

            Statistics.RecordSample(pong.ParseErrors, pong.UptimeMs, pong.ActiveMask);
            return new StickSample(pong.Advertising, pong.ActiveMask, pong.ParseErrors, pong.UptimeMs);
        }
        catch (StickException)
        {
            return null;
        }
    }

    /// <summary>
    /// The stick the user chose for advertising (MAC), or null. Only this stick is opened by the advertiser path; read by the locator as well.
    /// </summary>
    public string? PreferredId => ReadPreferredId(_preferences);

    /// <summary>
    /// Reads the stored preferred stick (empty or invalid text = none). Static so the locator of the module can use it before the service exists.
    /// </summary>
    /// <param name="preferences">The preferences.</param>
    public static string? ReadPreferredId(IPreferencesService preferences)
    {
        try
        {
            return StickSelection.NormalizeMac(preferences.Get(PreferredIdKey, string.Empty));
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidCastException)
        {
            return null;
        }
    }

    /// <summary>
    /// Chooses the stick BC2 advertises through (or clears the choice) and reconnects. The stick is not required to be plugged in.
    /// </summary>
    /// <param name="mac">MAC of the stick (any case), null or empty to clear.</param>
    /// <exception cref="StickToolException">invalid_argument, sets_in_use or flash_busy.</exception>
    public async Task SetPreferredAsync(string? mac)
    {
        var wanted = string.IsNullOrWhiteSpace(mac) ? null : StickSelection.NormalizeMac(mac)
            ?? throw new StickToolException("invalid_argument", "The stick must be given as a MAC address such as 70:AF:09:DF:54:68.");
        if (string.Equals(wanted, PreferredId, StringComparison.Ordinal))
        {
            return;
        }

        if (DeviceCount > 0)
        {
            throw new StickToolException("sets_in_use", "Devices of the host advertise through the stick: disconnect them first.");
        }

        if (IsExclusive)
        {
            throw new StickToolException("flash_busy", "The stick in use is being flashed.");
        }

        _preferences.Set(PreferredIdKey, wanted ?? string.Empty);
        _logger.LogInformation("USB stick chosen for advertising: {Mac}", wanted ?? "none");
        await ReplaceConnectionAsync().ConfigureAwait(false);
        await EnsureConnectedAsync(forceProbe: true).ConfigureAwait(false);
        RaiseChanged();
    }

    /// <summary>
    /// Asks every stick that is not in use who it is (one after the other, never the port of the open connection and never a stick that is
    /// being flashed) and remembers the answers for <see cref="GetStatus"/>.
    /// </summary>
    /// <param name="cancellationToken">Cancels the probes.</param>
    public async Task RefreshSticksAsync(CancellationToken cancellationToken = default)
    {
        var all = FindCandidates();
        ForgetUnplugged(all);

        foreach (var candidate in all)
        {
            if (_probe is null || IsExclusive || IsInUse(candidate) || IsFlashing(candidate))
            {
                continue;
            }

            var result = await _probe.ProbeAsync(candidate, cancellationToken).ConfigureAwait(false);
            RecordProbe(candidate, result);
        }

        RaiseChanged();
    }

    /// <summary>
    /// Remembers what is known about a stick (also used by the flasher after it wrote one).
    /// </summary>
    /// <param name="candidate">The stick.</param>
    /// <param name="result">What it answered.</param>
    internal void RecordProbe(StickCandidate candidate, StickProbeResult result)
    {
        lock (_lock)
        {
            _probed[StickKey(candidate)] = result;
        }
    }

    /// <summary>
    /// Asks one stick directly (the flasher uses it for the target; it is the only stick the probe opens then).
    /// </summary>
    /// <param name="candidate">The stick.</param>
    /// <param name="cancellationToken">Cancels the probe.</param>
    internal async Task<StickProbeResult> ProbeCandidateAsync(StickCandidate candidate, CancellationToken cancellationToken = default)
    {
        if (IsInUse(candidate))
        {
            return InUseResult();
        }

        var result = _probe is null
            ? new StickProbeResult(StickCandidateState.NoAnswer)
            : await _probe.ProbeAsync(candidate, cancellationToken).ConfigureAwait(false);
        RecordProbe(candidate, result);
        return result;
    }

    /// <summary>
    /// The sticks that exist now, found without opening anything (reserved ones included).
    /// </summary>
    internal IReadOnlyList<StickCandidate> ListSticks() => FindCandidates();

    /// <summary>
    /// Keeps the stick away from the hot plug poll and from device creation until the handle is disposed.
    /// </summary>
    /// <param name="candidate">The stick; it needs a MAC.</param>
    internal IDisposable ReserveStick(StickCandidate candidate)
        => _directory is not null && candidate.Serial is not null ? _directory.Reserve(candidate.Serial) : new NoReservation();

    /// <summary>
    /// The device name esptool should use for the stick: its by-id link, or null when it has none (it is then not written).
    /// </summary>
    /// <param name="candidate">The stick.</param>
    internal string? EsptoolPath(StickCandidate candidate) => _directory?.EsptoolPath(candidate);

    /// <summary>
    /// True when the open connection of the host is on this stick.
    /// </summary>
    /// <param name="candidate">The stick.</param>
    internal bool IsInUse(StickCandidate candidate)
    {
        var status = Connection.Status;
        return status.State == UsbStickState.Connected && string.Equals(status.PortName, candidate.Port, StringComparison.Ordinal);
    }

    private bool IsFlashing(StickCandidate candidate) => _directory is not null && candidate.Serial is not null && _directory.IsReserved(candidate.Serial);

    /// <summary>
    /// Keeps what the open connection told about the stick in use. The connection is the only source for it (the port is never probed a
    /// second time), so without this the answer is lost the moment the connection ends (idle close, a flash of another stick, a change of the
    /// chosen stick) and the stick would show as "not checked yet" although the host knew its firmware a moment ago. The stick is
    /// identified by its MAC, so a different stick on the same port, or the same one after it was unplugged, does not inherit the answer.
    /// </summary>
    /// <param name="candidate">The stick in use.</param>
    /// <param name="inUse">What the connection reports.</param>
    private void RememberInUse(StickCandidate candidate, StickProbeResult inUse)
    {
        if (inUse.Firmware is not null)
        {
            RecordProbe(candidate, inUse with { State = StickCandidateState.Bc2Firmware });
        }
    }

    /// <summary>
    /// Forgets what is known about a stick, because it is about to change (the flasher calls it when the write starts: if the write
    /// fails the stick may stay dead or in its bootloader, and the old firmware must not be shown for it).
    /// </summary>
    /// <param name="mac">MAC of the stick.</param>
    internal void ForgetProbe(string mac)
    {
        lock (_lock)
        {
            _probed.Remove(StickSelection.NormalizeMac(mac) ?? mac);
        }
    }

    /// <summary>
    /// Drops the remembered answers of sticks that are no longer plugged in, so a stick that is plugged in again is asked again.
    /// </summary>
    /// <param name="candidates">The sticks that exist now.</param>
    private void ForgetUnplugged(IReadOnlyList<StickCandidate> candidates)
    {
        var keys = candidates.Select(StickKey).ToHashSet(StringComparer.Ordinal);
        lock (_lock)
        {
            foreach (var stale in _probed.Keys.Where(k => !keys.Contains(k)).ToList())
            {
                _probed.Remove(stale);
            }
        }
    }

    private StickProbeResult InUseResult()
    {
        var info = Connection.Info;
        return new StickProbeResult(StickCandidateState.InUse, info?.FirmwareVersion, info is null ? null : $"{info.ProtoMajor}.{info.ProtoMinor}", info?.DeviceId);
    }

    private static string StickKey(StickCandidate candidate) => StickSelection.NormalizeMac(candidate.Serial) ?? candidate.Port;

    /// <summary>
    /// The list of the settings page: every stick with its state. The stick in use is described from the open connection, the others from
    /// the last probe (<see cref="StickCandidateState.Unknown"/> before the first one).
    /// </summary>
    private IReadOnlyList<StickCandidateInfo> DescribeSticks(IReadOnlyList<StickCandidate> candidates)
    {
        var preferred = PreferredId;
        ForgetUnplugged(candidates);
        var list = new List<StickCandidateInfo>();
        foreach (var candidate in candidates)
        {
            StickProbeResult result;
            if (IsInUse(candidate))
            {
                result = InUseResult();
                RememberInUse(candidate, result);
            }
            else if (IsFlashing(candidate))
            {
                result = new StickProbeResult(StickCandidateState.Flashing);
            }
            else
            {
                lock (_lock)
                {
                    result = _probed.GetValueOrDefault(StickKey(candidate)) ?? new StickProbeResult(StickCandidateState.Unknown);
                }
            }

            var isPreferred = preferred is not null && string.Equals(StickSelection.NormalizeMac(candidate.Serial), preferred, StringComparison.Ordinal);
            list.Add(new StickCandidateInfo(candidate, result.State, result.Firmware, result.Protocol, isPreferred));
        }

        return list;
    }

    /// <summary>
    /// How the stick for advertising is chosen right now, and which one that is.
    /// </summary>
    private (StickChoice Choice, string? ChosenId) DescribeChoice(IReadOnlyList<StickCandidate> candidates)
    {
        var preferred = PreferredId;
        var present = candidates.Select(c => StickSelection.NormalizeMac(c.Serial)).Where(m => m is not null).ToList();
        if (preferred is not null)
        {
            return present.Contains(preferred) ? (StickChoice.Pinned, preferred) : (StickChoice.PinnedMissing, null);
        }

        var first = StickSelection.Usable(candidates, null, _ => false).FirstOrDefault();
        return (candidates.Count > 1 ? StickChoice.AutomaticMultiple : StickChoice.Automatic, StickSelection.NormalizeMac(first?.Serial));
    }

    /// <summary>
    /// Describes the stick.
    /// </summary>
    public StickStatusSnapshot GetStatus()
    {
        var connection = Connection;
        var status = connection.Status;
        var info = connection.Info;
        var candidates = FindCandidates();
        var port = status.State == UsbStickState.Connected ? status.PortName : null;
        var byId = port is null ? null : candidates.FirstOrDefault(c => c.Port == port)?.ById;

        List<StickSetInfo> sets;
        lock (_lock)
        {
            sets = _devices.Select(d => d.Describe()).ToList();
        }

        sets.AddRange(TestAdvertiser.Describe());
        var (choice, chosenId) = DescribeChoice(candidates);
        return new StickStatusSnapshot(
            Mode,
            StateName(status.State),
            port,
            byId,
            status.State == UsbStickState.Connected ? info?.FirmwareVersion : null,
            status.State == UsbStickState.Connected && info is not null ? $"{info.ProtoMajor}.{info.ProtoMinor}" : null,
            status.State == UsbStickState.Connected ? info?.DeviceId : null,
            info is null || status.State != UsbStickState.Connected
                ? null
                : new StickCapabilities(
                    info.MaxSets, info.MinInterval, info.MaxInterval, info.KeepAliveMs, info.MaxDataWithFlags, info.MaxDataNoFlags,
                    info.UsableSets, info.ShaperFlags, info.MaxVirtualSets, info.PhysicalSets),
            sets.OrderBy(s => s.SetId).ToList(),
            candidates,
            DescribeSticks(candidates),
            PreferredId,
            choice,
            chosenId,
            status.SetsInUse,
            status.SetsTotal,
            status.IsFull,
            status.RefusedLeases,
            KernelAdvertisers);
    }

    /// <summary>
    /// Disposes the connection (every set stops, the port closes) and creates a fresh one. Used by the flasher so that nothing
    /// holds the port while it is written. Fails when devices of the host hold sets: they would be left without a lease.
    /// </summary>
    /// <exception cref="InvalidOperationException">Devices of the host use the stick.</exception>
    public async Task ReplaceConnectionAsync()
    {
        if (DeviceCount > 0)
        {
            throw new InvalidOperationException("Devices of the host advertise through the stick.");
        }

        await TestAdvertiser.StopAllAsync().ConfigureAwait(false);
        UsbStickConnection old;
        lock (_lock)
        {
            old = _connection;
            _connection = CreateConnection();
            _lastProbed = [];
            _ticksSinceProbe = RetryTicks;
        }

        old.StatusChanged -= OnConnectionStatusChanged;
        old.Dispose();
        RaiseChanged();
    }

    /// <summary>
    /// One step of the hot plug poll (the loop calls it once per interval; tests call it directly).
    /// </summary>
    internal async Task PollOnceAsync()
    {
        if (Mode == LinuxUsbAdvertiserMode.Off || IsExclusive)
        {
            return;
        }

        await PollStepAsync().ConfigureAwait(false);

        // the mode may have gone to Off while the step probed: the poll no longer restarts the idle timer, so arm it here
        if (Mode == LinuxUsbAdvertiserMode.Off && Connection.IsConnected)
        {
            await ArmIdleCloseAsync(Connection, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The work of one poll: restart the idle timer while connected, otherwise probe a new or retried port.
    /// </summary>
    private async Task PollStepAsync()
    {

        var connection = Connection;
        var state = connection.Status.State;
        if (state == UsbStickState.Connected)
        {
            // a call while connected restarts the idle timer of the connection: the port stays open
            await connection.TryConnectAsync().ConfigureAwait(false);
            return;
        }

        var ports = connection.ListCandidatePortNames().OrderBy(p => p, StringComparer.Ordinal).ToArray();
        if (ports.Length == 0)
        {
            _lastProbed = [];
            return;
        }

        var changed = !ports.SequenceEqual(_lastProbed, StringComparer.Ordinal);
        if (changed || state == UsbStickState.Idle || _ticksSinceProbe >= RetryTicks)
        {
            _lastProbed = ports;
            _ticksSinceProbe = 0;
            _logger.LogDebug("USB stick: candidate port(s) {Ports}, probing", string.Join(",", ports));
            await connection.ProbeAfterArrivalAsync().ConfigureAwait(false);
        }
        else
        {
            _ticksSinceProbe++;
        }
    }

    /// <summary>
    /// Stops the poll and releases the connection.
    /// </summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        StopPolling();
        _connection.StatusChanged -= OnConnectionStatusChanged;
        _connection.Dispose();
    }

    /// <summary>
    /// Reads the stored mode; anything that is not one of the three names means Off.
    /// </summary>
    private LinuxUsbAdvertiserMode ReadMode()
    {
        try
        {
            return _preferences.Get(LinuxUsbAdvertiserModes.PreferenceKey, LinuxUsbAdvertiserMode.Off);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException or InvalidCastException)
        {
            _logger.LogWarning("Invalid USB advertiser preference, using Off: {Message}", ex.Message);
            return LinuxUsbAdvertiserMode.Off;
        }
    }

    /// <summary>
    /// Remembers the stick a connection just opened, at once and not only when somebody reads the status: the connection may close again
    /// before the next read (mode Off closes it a few seconds after the last use).
    /// </summary>
    /// <param name="connection">The connection that reached the Connected state.</param>
    private void RememberConnectedStick(UsbStickConnection connection)
    {
        var info = connection.Info;
        var port = connection.Status.PortName;
        if (info is null || port is null)
        {
            return;
        }

        try
        {
            var candidate = FindCandidates().FirstOrDefault(c => string.Equals(c.Port, port, StringComparison.Ordinal));
            if (candidate is not null)
            {
                RememberInUse(candidate, new StickProbeResult(StickCandidateState.InUse, info.FirmwareVersion, $"{info.ProtoMajor}.{info.ProtoMinor}", info.DeviceId));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // This runs inside the status event of the connection: a stick that is unplugged while sysfs is read must only mean
            // "nothing remembered", never an exception on the flow of the connection.
            _logger.LogDebug("The stick on {Port} could not be remembered: {Message}", port, ex.Message);
        }
    }

    private UsbStickConnection CreateConnection()
    {
        var connection = new UsbStickConnection(_locator, _loggers.CreateLogger<UsbStickConnection>(), _clock);
        connection.StatusChanged += OnConnectionStatusChanged;
        return connection;
    }

    /// <summary>
    /// Counts losses and returns, drops the test sets of a lost session and passes the change on.
    /// </summary>
    private void OnConnectionStatusChanged(object? sender, EventArgs e)
    {
        var connection = (UsbStickConnection)sender!;
        var state = connection.Status.State;
        if (state == UsbStickState.Connected)
        {
            RememberConnectedStick(connection);
        }

        var previous = Interlocked.Exchange(ref _lastState, state);
        if (previous != state)
        {
            if (state == UsbStickState.Lost)
            {
                Statistics.RecordLoss();
            }
            else if (state == UsbStickState.Connected && previous == UsbStickState.Lost)
            {
                Statistics.RecordReconnect();
            }

            if (state is UsbStickState.Lost or UsbStickState.NotFound or UsbStickState.Idle)
            {
                TestAdvertiser.Forget();
            }
        }

        RaiseChanged();
    }

    private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// Lets the test advertiser report that its sets changed.
    /// </summary>
    internal void RaiseChangedFromTest() => RaiseChanged();

    private void Release(LinuxStickAdvertiserDevice device)
    {
        lock (_lock)
        {
            _devices.Remove(device);
        }

        RaiseChanged();
    }

    /// <summary>
    /// Runs the probe from the synchronous device creation on the pool and waits at most one second for it.
    /// </summary>
    private bool ProbeBlocking(UsbStickConnection connection)
    {
        try
        {
            var probe = Task.Run(() => connection.TryConnectAsync());
            return probe.Wait(_createProbeTimeout) && probe.Result;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("USB stick probe failed: {Message}", ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Best effort STOP_ALL (nothing must stay on air when the host ends); the stick stops by itself after its keep-alive anyway.
    /// </summary>
    private async Task StopAllOnStickAsync()
    {
        if (!Connection.IsConnected)
        {
            return;
        }

        try
        {
            await Connection.RequestAckAsync(StickProtocol.TypeStopAll, []).ConfigureAwait(false);
        }
        catch (StickException ex)
        {
            _logger.LogDebug("USB stick: STOP_ALL not confirmed: {Message}", ex.Message);
        }
    }

    private IReadOnlyList<StickCandidate> FindCandidates()
        => _directory is not null
            ? _directory.FindCandidates()
            : _locator.ListCandidatePortNames().Select(p => new StickCandidate(p, null, LinuxStickLocator.StickVid, LinuxStickLocator.StickPid, null)).ToList();

    private void StartPolling()
    {
        lock (_lock)
        {
            if (_loop is not null || _disposed)
            {
                return;
            }

            _loop = new CancellationTokenSource();
            var token = _loop.Token;
            _ = Task.Run(() => PollLoopAsync(token));
        }
    }

    private void StopPolling()
    {
        CancellationTokenSource? loop;
        lock (_lock)
        {
            loop = _loop;
            _loop = null;
        }

        loop?.Cancel();
    }

    private async Task PollLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await PollOnceAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug("USB stick poll failed: {Message}", ex.Message);
                }

                await _delay(_pollInterval, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // the mode went to Off or the host ends
        }
    }

    /// <summary>
    /// Reservation handle for a locator that cannot reserve (nothing to release).
    /// </summary>
    private sealed class NoReservation : IDisposable
    {
        public void Dispose()
        {
        }
    }

    /// <summary>
    /// Handle of <see cref="BeginExclusive"/>.
    /// </summary>
    private sealed class ExclusiveHandle(LinuxStickService owner) : IDisposable
    {
        private LinuxStickService? _owner = owner;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _owner, null) is { } service)
            {
                Interlocked.Decrement(ref service._exclusive);
            }
        }
    }

    /// <summary>
    /// The state as the lower case name the status output uses.
    /// </summary>
    internal static string StateName(UsbStickState state) => state switch
    {
        UsbStickState.NotFound => "not_found",
        UsbStickState.Connected => "connected",
        UsbStickState.Idle => "idle",
        UsbStickState.Lost => "lost",
        UsbStickState.Incompatible => "incompatible",
        _ => state.ToString().ToLowerInvariant(),
    };
}
