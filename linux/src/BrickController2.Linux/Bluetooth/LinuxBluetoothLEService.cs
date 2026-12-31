// LinuxBluetoothLEService: IBluetoothLEService on top of BlueZ (scan, known devices) and an advertising transport.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.Linux.BlueZ;
using BrickController2.Linux.UsbStick;
using BrickController2.PlatformServices.BluetoothLE;
using Microsoft.Extensions.Logging;

namespace BrickController2.Linux.Bluetooth;

/// <summary>
/// The Linux Bluetooth stack of the host. Scanning uses BlueZ discovery (one scan at a time), connections go through
/// <see cref="LinuxBluetoothLEDevice"/>, advertising through an <see cref="IAdvertisingTransport"/>.
/// </summary>
public sealed class LinuxBluetoothLEService : IBluetoothLEService
{
    private readonly IBlueZClient _client;
    private readonly string _adapter;
    private readonly Func<Task<IAdvertisingTransport?>> _transportFactory;
    private readonly ILogger<LinuxBluetoothLEService> _logger;
    private readonly SemaphoreSlim _scanLock = new(1, 1);
    private readonly ConcurrentDictionary<string, LinuxBluetoothLEDevice> _devices = new();
    private readonly AdvertisingInstancePool _instances = new();
    private readonly IStickAdvertiserSelector? _stick;
    private readonly AdvertisingShaper _shaper;
    private readonly AdvertisingShaperOptions _shaperOptions;
    private IAdvertisingTransport? _transport;
    private bool _transportResolved;

    /// <summary>
    /// Creates the service.
    /// </summary>
    /// <param name="client">BlueZ facade.</param>
    /// <param name="adapter">Adapter name, for example hci0.</param>
    /// <param name="transportFactory">Chooses the advertising transport (see <see cref="AdvertisingTransportSelector"/>).</param>
    /// <param name="logger">Logger.</param>
    /// <param name="useShaper">True: advertising devices share the hardware sets through the advertising shaper; false: one instance per device.</param>
    /// <param name="advertisingSets">Number of hardware advertising sets the shaper may use (see <see cref="ClampSets"/>).</param>
    /// <param name="advertisingDwellMs">Dwell of a telegram on a set in milliseconds (see <see cref="ClampDwell"/>).</param>
    /// <param name="stick">Optional USB advertiser stick; asked before the kernel advertiser is used (null = no stick support).</param>
    public LinuxBluetoothLEService(
        IBlueZClient client,
        string adapter,
        Func<Task<IAdvertisingTransport?>> transportFactory,
        ILogger<LinuxBluetoothLEService> logger,
        bool useShaper = false,
        int advertisingSets = 1,
        int advertisingDwellMs = DefaultDwellMs,
        IStickAdvertiserSelector? stick = null)
    {
        _stick = stick;
        _client = client;
        _adapter = adapter;
        _transportFactory = transportFactory;
        _logger = logger;
        UseShaper = useShaper;
        _shaperOptions = new AdvertisingShaperOptions { MaxSets = ClampSets(advertisingSets), Dwell = TimeSpan.FromMilliseconds(ClampDwell(advertisingDwellMs)) };
        // the shaper always exists; without streams it is idle and runs no pump
        _shaper = new AdvertisingShaper(CreateSlot, _shaperOptions, logger);
        _logger.LogInformation("Advertising shaper: {Mode}, {Sets} hardware set(s), dwell {Dwell} ms", useShaper ? "on" : "off", _shaperOptions.MaxSets, (int)_shaperOptions.Dwell.TotalMilliseconds);
        if (!useShaper)
        {
            // measured on a Raspberry Pi 5 (CYW43455, no extended advertising, task 238): the kernel then ignores the interval of an
            // instance and sends one event per 100..150 ms, about 8 telegrams per second and device; only the shaper's data updates
            // (every update restarts the advertising and sends at once) raise that to what a hub such as the MK6.0 needs
            _logger.LogInformation("Advertising shaper is off: on a controller without extended advertising (Raspberry Pi) a device gets about 8 telegrams per second; set BC2_ADVERTISING_SHAPER=on for motor control");
        }
    }

    /// <summary>
    /// True when advertising devices go through the shaper.
    /// </summary>
    public bool UseShaper { get; }

    /// <summary>
    /// The advertising shaper of this service (it only carries streams while <see cref="UseShaper"/> is true). Exposed so that a
    /// host layer can offer diagnostics for it; the shaper itself has no MCP or UI knowledge.
    /// </summary>
    public AdvertisingShaper Shaper => _shaper;

    /// <summary>
    /// Number of hardware advertising sets the shaper may use (after clamping).
    /// </summary>
    public int AdvertisingSets => _shaperOptions.MaxSets;

    /// <summary>
    /// Dwell of a telegram on a shaper set in milliseconds (after clamping).
    /// </summary>
    public int AdvertisingDwellMs => (int)_shaperOptions.Dwell.TotalMilliseconds;

    /// <summary>
    /// Upper bound of the number of sets: the number of hardware sets is a setting, never more than the 32 the shaper allows.
    /// </summary>
    public const int MaxConfigurableSets = 32;

    /// <summary>
    /// Default dwell on Linux (the shared option has 120 ms, tuned for Android).
    /// </summary>
    public const int DefaultDwellMs = 40;

    /// <summary>
    /// Limits the configured dwell to 20..1000 ms.
    /// </summary>
    /// <param name="milliseconds">Configured value.</param>
    public static int ClampDwell(int milliseconds) => Math.Clamp(milliseconds, 20, 1000);

    /// <summary>
    /// Limits the configured number of hardware sets to 1..<see cref="MaxConfigurableSets"/>.
    /// </summary>
    /// <param name="sets">Configured value.</param>
    public static int ClampSets(int sets) => Math.Clamp(sets, 1, MaxConfigurableSets);

    /// <summary>
    /// Time a targeted discovery may take to find a device that BlueZ has forgotten.
    /// </summary>
    public TimeSpan KnownDeviceDiscoveryTimeout { get; set; } = TimeSpan.FromSeconds(8);

    /// <inheritdoc />
    public Task<bool> IsBluetoothLESupportedAsync() => _client.AdapterExistsAsync();

    /// <inheritdoc />
    public async Task<bool> IsBluetoothLEAdvertisingSupportedAsync()
    {
        var stickUsable = _stick is { Mode: not LinuxUsbAdvertiserMode.Off } stick && stick.IsAdvertisingAvailable;
        if (_stick?.Mode == LinuxUsbAdvertiserMode.Only || stickUsable)
        {
            return stickUsable; // with the mode Only the kernel advertiser does not count, with Auto the stick is enough
        }

        return await _client.AdapterExistsAsync().ConfigureAwait(false) && await GetTransportAsync().ConfigureAwait(false) is not null;
    }

    /// <inheritdoc />
    public async Task<bool> IsBluetoothOnAsync()
        => await _client.AdapterExistsAsync().ConfigureAwait(false) && await _client.IsPoweredAsync().ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<bool> ScanDevicesAsync(Action<ScanResult> scanCallback, CancellationToken token)
    {
        // a scan session is exclusive: a second caller gets false like on Windows
        if (!await _scanLock.WaitAsync(0, CancellationToken.None).ConfigureAwait(false))
        {
            return false;
        }

        try
        {
            using var subscription = _client.SubscribeDeviceUpdates(device => scanCallback(ScanAdRebuilder.Rebuild(device)));
            await _client.StartDiscoveryAsync().ConfigureAwait(false);
            try
            {
                await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // the normal way a scan ends
            }

            await _client.StopDiscoveryAsync().ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // any failure (a BlueZ error, a lost D-Bus connection, ...) ends the scan with false, but never silently
            _logger.LogWarning(ex, "Scan failed");
            return false;
        }
        finally
        {
            _scanLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<IBluetoothLEDevice?> GetKnownDeviceAsync(string address)
    {
        if (_devices.TryGetValue(address, out var existing))
        {
            return existing;
        }

        var info = await _client.FindDeviceAsync(address).ConfigureAwait(false) ?? await DiscoverAsync(address).ConfigureAwait(false);
        if (info is null)
        {
            return null;
        }

        return _devices.GetOrAdd(address, _ => new LinuxBluetoothLEDevice(_client, info.Path));
    }

    /// <inheritdoc />
    public IBluetoothLEAdvertiserDevice? CreateBluetoothLEAdvertiserDevice()
    {
        var device = CreateAdvertiserDevice();
        if (device is null)
        {
            // tells the connect attempt of this flow (if one is watched) that the device ends without any advertiser
            StickConnectAttempt.NoteNoAdvertiser();
        }

        return device;
    }

    /// <summary>
    /// The advertiser for a device: a set of the USB stick, or the kernel advertiser, or null when neither is allowed or available.
    /// </summary>
    private IBluetoothLEAdvertiserDevice? CreateAdvertiserDevice()
    {
        // the USB stick first (mode Auto and Only); the kernel advertiser is the fallback of Auto and never used with Only
        if (_stick is { Mode: not LinuxUsbAdvertiserMode.Off } stick)
        {
            var onStick = stick.TryCreateAdvertiserDevice();
            if (onStick is not null || stick.Mode == LinuxUsbAdvertiserMode.Only)
            {
                return onStick;
            }
        }

        // the transport is resolved lazily and synchronously here: the core calls this from synchronous code
        var transport = GetTransportAsync().GetAwaiter().GetResult();
        if (transport is null)
        {
            // Visible: the device then cannot connect (the core reports Error). With the USB stick full this is the case where
            // the fallback of Auto failed as well.
            _logger.LogWarning("No advertising transport for the kernel advertiser: the device gets no advertiser");
            return null;
        }

        IBluetoothLEAdvertiserDevice kernel = UseShaper ? _shaper.CreateStream() : new LinuxAdvertiserDevice(transport, _instances, _logger);

        // with a stick in the picture the status of the stick counts the advertisers that run on the kernel
        return _stick is null ? kernel : new TrackedKernelAdvertiser(kernel, _stick.TrackKernelAdvertiser());
    }

    /// <summary>
    /// Slot factory of the shaper: a new, not yet started set on the advertising transport; null without a transport.
    /// Called from pool threads, so resolving the transport synchronously is fine.
    /// </summary>
    /// <param name="kind">Kind of set the shaper wants. It makes no difference here: a set is a kernel instance whose data
    /// is replaced in place, and the transport builds the AD structure per telegram (see <see cref="AdvertisementBuilder"/>),
    /// so every set can carry both kinds of telegrams. With one hardware set the two kinds simply take turns.</param>
    private IAdvertisingSlot? CreateSlot(AdvertisingKind kind)
    {
        var transport = GetTransportAsync().GetAwaiter().GetResult();
        return transport is null ? null : new LinuxAdvertisingSlot(transport, _instances, _logger);
    }

    /// <summary>
    /// Removes advertising instances an earlier run of this host left in the kernel (they keep transmitting their last
    /// telegram for ever, for example the last motor command). Runs at service start.
    /// </summary>
    /// <remarks>
    /// The kernel does not list such an instance (only numbers up to the count of active instances are visible), so the
    /// numbers are tried one by one. Only numbers this host can hand out are cleared: bluetoothd takes the lowest free numbers
    /// and reports their count (<c>ActiveInstances</c>), so the pool of this host starts above that count and the cleanup
    /// covers exactly that range, from the top of the controller's range downwards. A number without an instance answers
    /// "invalid parameters" and is skipped. Trade-off: this host owns every number above bluetoothd's count, so with five
    /// parallel devices a bluetoothd advertisement registered later could collide with the last number; the controller has
    /// only five. When the count of bluetoothd cannot be read the pool keeps the whole range but only the top
    /// <see cref="MinClearedWithoutCount"/> numbers are cleared (a motor that keeps running is worse than a lost foreign
    /// advertisement, but a foreign advertisement must not be removed on a guess); a warning is logged.
    /// </remarks>
    /// <returns>The numbers that really held an instance and were removed.</returns>
    public async Task<IReadOnlyList<int>> RemoveOrphanedInstancesAsync()
    {
        var transport = await GetTransportAsync().ConfigureAwait(false);
        if (transport is not IAdvertisingInstanceCleaner cleaner)
        {
            return []; // BlueZ advertisements end with the D-Bus connection: nothing can be orphaned
        }

        try
        {
            var bluezCount = await _client.GetActiveAdvertisingInstancesAsync().ConfigureAwait(false);
            int lowest;
            if (bluezCount is { } own)
            {
                lowest = own + 1;
                _instances.Lowest = lowest; // the hand-out range of this host
            }
            else
            {
                lowest = Math.Max(1, transport.MaxInstances - MinClearedWithoutCount + 1);
                _logger.LogWarning("The number of bluetoothd's own advertising instances cannot be read: only clearing {Lowest}..{Highest}", lowest, transport.MaxInstances);
            }

            var removed = new List<int>();
            for (var number = transport.MaxInstances; number >= lowest; number--)
            {
                if (cleaner.RemoveIfPresent(number))
                {
                    removed.Add(number);
                }
            }

            if (removed.Count > 0)
            {
                _logger.LogWarning("Removed advertising instance(s) {Instances} that were still active", string.Join(",", removed));
            }

            return removed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // also a dead D-Bus connection (reading the count of bluetoothd's instances): log and carry on
            _logger.LogWarning(ex, "Clearing the advertising instances failed");
            return [];
        }
    }

    /// <summary>
    /// How many numbers from the top are cleared when the number of bluetoothd's own instances is unknown.
    /// </summary>
    private const int MinClearedWithoutCount = 3;

    /// <summary>
    /// Orderly end of the advertising: stops the shaper, removes every instance this process still holds and then whatever
    /// else of this host is left in the kernel, so no telegram stays on air after the process is gone.
    /// </summary>
    public async Task ShutdownAdvertisingAsync()
    {
        try
        {
            if (_stick is not null)
            {
                await _stick.ShutdownAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Shutting down the USB stick advertiser failed");
        }

        _shaper.Dispose();
        IAdvertisingTransport? transport;
        try
        {
            transport = await GetTransportAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // e.g. the BlueZ fallback needs a D-Bus connection that is gone: the kernel instances of the mgmt transport cannot exist then
            _logger.LogWarning(ex, "No advertising transport at shutdown, nothing to remove");
            return;
        }

        if (transport is null)
        {
            return;
        }

        await RemoveAsync(_instances.InUse(), "of this process").ConfigureAwait(false);
        foreach (var number in _instances.InUse())
        {
            _instances.Release(number);
        }

        await RemoveOrphanedInstancesAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Removes instances one by one; a failure of one does not stop the others.
    /// </summary>
    private async Task RemoveAsync(IReadOnlyList<int> numbers, string what)
    {
        foreach (var number in numbers)
        {
            try
            {
                await _transport!.RemoveAsync(number).ConfigureAwait(false);
                _logger.LogInformation("Removed advertising instance {Instance} ({What})", number, what);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Removing advertising instance {Instance} failed", number);
            }
        }
    }

    /// <summary>
    /// Short targeted discovery for a device BlueZ does not know (cache empty after a restart).
    /// </summary>
    private async Task<BlueZDeviceInfo?> DiscoverAsync(string address)
    {
        var found = new TaskCompletionSource<BlueZDeviceInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = _client.SubscribeDeviceUpdates(d =>
        {
            if (string.Equals(d.Address, address, StringComparison.OrdinalIgnoreCase))
            {
                found.TrySetResult(d);
            }
        });

        // when a scan is already running discovery is on; otherwise start our own and stop it afterwards
        var ownDiscovery = await _scanLock.WaitAsync(0).ConfigureAwait(false);
        try
        {
            if (ownDiscovery)
            {
                await _client.StartDiscoveryAsync().ConfigureAwait(false);
            }

            var done = await Task.WhenAny(found.Task, Task.Delay(KnownDeviceDiscoveryTimeout)).ConfigureAwait(false);
            return done == found.Task ? found.Task.Result : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Discovery for {Address} failed", address);
            return null;
        }
        finally
        {
            if (ownDiscovery)
            {
                try
                {
                    await _client.StopDiscoveryAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug(ex, "Stopping the discovery failed (best effort)");
                }

                _scanLock.Release();
            }
        }
    }

    /// <summary>
    /// Resolves the advertising transport once.
    /// </summary>
    private async Task<IAdvertisingTransport?> GetTransportAsync()
    {
        if (!_transportResolved)
        {
            _transport = await _transportFactory().ConfigureAwait(false);
            _transportResolved = true;
        }

        return _transport;
    }
}
