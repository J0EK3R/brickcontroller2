// LinuxBluetoothLEService: IBluetoothLEService on top of BlueZ (scan, known devices) and an advertising transport.
using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.Linux.BlueZ;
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
    private IAdvertisingTransport? _transport;
    private bool _transportResolved;

    /// <summary>
    /// Creates the service.
    /// </summary>
    /// <param name="client">BlueZ facade.</param>
    /// <param name="adapter">Adapter name, for example hci0.</param>
    /// <param name="transportFactory">Chooses the advertising transport (see <see cref="AdvertisingTransportSelector"/>).</param>
    /// <param name="logger">Logger.</param>
    public LinuxBluetoothLEService(IBlueZClient client, string adapter, Func<Task<IAdvertisingTransport?>> transportFactory, ILogger<LinuxBluetoothLEService> logger)
    {
        _client = client;
        _adapter = adapter;
        _transportFactory = transportFactory;
        _logger = logger;
    }

    /// <summary>
    /// Time a targeted discovery may take to find a device that BlueZ has forgotten.
    /// </summary>
    public TimeSpan KnownDeviceDiscoveryTimeout { get; set; } = TimeSpan.FromSeconds(8);

    /// <inheritdoc />
    public Task<bool> IsBluetoothLESupportedAsync() => _client.AdapterExistsAsync();

    /// <inheritdoc />
    public async Task<bool> IsBluetoothLEAdvertisingSupportedAsync()
        => await _client.AdapterExistsAsync().ConfigureAwait(false) && await GetTransportAsync().ConfigureAwait(false) is not null;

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
        catch (Exception ex) when (ex is BlueZException)
        {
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
        // the transport is resolved lazily and synchronously here: the core calls this from synchronous code
        var transport = GetTransportAsync().GetAwaiter().GetResult();
        return transport is null ? null : new LinuxAdvertiserDevice(transport, _instances, _logger);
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
        catch (BlueZException ex)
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
                catch (BlueZException)
                {
                    // best effort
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
