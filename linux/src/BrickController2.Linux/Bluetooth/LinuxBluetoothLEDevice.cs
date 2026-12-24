// LinuxBluetoothLEDevice: one GATT peripheral reached through BlueZ.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.Linux.BlueZ;
using BrickController2.PlatformServices.BluetoothLE;

namespace BrickController2.Linux.Bluetooth;

/// <summary>
/// <see cref="IBluetoothLEDevice"/> on top of <see cref="IBlueZClient"/>. BlueZ rejects overlapping GATT operations on a
/// device, so every operation is serialised per device (with a bounded retry on "InProgress").
/// </summary>
public sealed class LinuxBluetoothLEDevice : IBluetoothLEDevice
{
    private const int MaxInProgressRetries = 5;

    private readonly IBlueZClient _client;
    private readonly string _devicePath;
    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly List<IDisposable> _subscriptions = new();
    private readonly Dictionary<Guid, string> _paths = new();
    private volatile BluetoothLEDeviceState _state = BluetoothLEDeviceState.Disconnected;

    /// <summary>
    /// Creates the device wrapper.
    /// </summary>
    /// <param name="client">BlueZ facade.</param>
    /// <param name="devicePath">D-Bus path of the device.</param>
    public LinuxBluetoothLEDevice(IBlueZClient client, string devicePath)
    {
        _client = client;
        _devicePath = devicePath;
    }

    /// <summary>
    /// Time allowed for BlueZ to resolve the GATT database after connecting.
    /// </summary>
    public TimeSpan ServicesResolveTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Delay between two retries after an "InProgress" error.
    /// </summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromMilliseconds(40);

    /// <inheritdoc />
    public BluetoothLEDeviceState State => _state;

    /// <inheritdoc />
    public async Task<IEnumerable<IGattService>?> ConnectAndDiscoverServicesAsync(
        bool autoConnect,
        Action<Guid, byte[]?> onCharacteristicChanged,
        Action<IBluetoothLEDevice> onDeviceDisconnected,
        CancellationToken token)
    {
        await _operations.WaitAsync(token).ConfigureAwait(false);
        try
        {
            _state = BluetoothLEDeviceState.Connecting;
            _subscriptions.Add(_client.SubscribeConnection(_devicePath, connected =>
            {
                if (!connected && _state != BluetoothLEDeviceState.Disconnecting && _state != BluetoothLEDeviceState.Disconnected)
                {
                    _state = BluetoothLEDeviceState.Disconnected;
                    onDeviceDisconnected(this);
                }
            }));

            await WithRetryAsync(() => _client.ConnectAsync(_devicePath, token)).ConfigureAwait(false);
            _state = BluetoothLEDeviceState.Discovering;

            if (!await _client.WaitServicesResolvedAsync(_devicePath, ServicesResolveTimeout, token).ConfigureAwait(false))
            {
                await CleanUpAfterFailedConnectAsync().ConfigureAwait(false);
                return null;
            }

            var services = await _client.GetServicesAsync(_devicePath).ConfigureAwait(false);
            var result = new List<IGattService>();
            foreach (var service in services)
            {
                var characteristics = service.Characteristics.Select(c => new LinuxGattCharacteristic(c.Uuid, c.Path)).ToList();
                foreach (var c in characteristics)
                {
                    _paths[c.Uuid] = c.Path;
                    var uuid = c.Uuid;
                    _subscriptions.Add(_client.SubscribeCharacteristic(c.Path, value => onCharacteristicChanged(uuid, value)));
                }

                result.Add(new LinuxGattService(service.Uuid, characteristics));
            }

            _state = BluetoothLEDeviceState.Connected;
            return result;
        }
        catch
        {
            await CleanUpAfterFailedConnectAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            _operations.Release();
        }
    }

    /// <inheritdoc />
    public async Task DisconnectAsync()
    {
        await _operations.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_state == BluetoothLEDeviceState.Disconnected && _subscriptions.Count == 0)
            {
                return;
            }

            _state = BluetoothLEDeviceState.Disconnecting;
            foreach (var path in _paths.Values)
            {
                try
                {
                    await _client.StopNotifyAsync(path).ConfigureAwait(false);
                }
                catch (BlueZException)
                {
                    // notifications that were never started or a device that is already gone
                }
            }

            ReleaseSubscriptions();
            try
            {
                await _client.DisconnectAsync(_devicePath).ConfigureAwait(false);
            }
            catch (BlueZException)
            {
                // already disconnected
            }

            _state = BluetoothLEDeviceState.Disconnected;
        }
        finally
        {
            _operations.Release();
        }
    }

    /// <inheritdoc />
    public Task<bool> EnableNotificationAsync(IGattCharacteristic characteristic, CancellationToken token)
        => RunAsync(async () => await WithRetryAsync(() => _client.StartNotifyAsync(PathOf(characteristic))).ConfigureAwait(false), token);

    /// <inheritdoc />
    public Task<bool> DisableNotificationAsync(IGattCharacteristic characteristic, CancellationToken token)
        => RunAsync(async () => await WithRetryAsync(() => _client.StopNotifyAsync(PathOf(characteristic))).ConfigureAwait(false), token);

    /// <inheritdoc />
    public async Task<byte[]?> ReadAsync(IGattCharacteristic characteristic, CancellationToken token)
    {
        byte[]? value = null;
        var ok = await RunAsync(async () => value = await WithRetryAsync(() => _client.ReadValueAsync(PathOf(characteristic), token)).ConfigureAwait(false), token)
            .ConfigureAwait(false);
        return ok ? value : null;
    }

    /// <inheritdoc />
    public Task<bool> WriteAsync(IGattCharacteristic characteristic, byte[] data, CancellationToken token)
        => RunAsync(async () => await WithRetryAsync(() => _client.WriteValueAsync(PathOf(characteristic), data, true, token)).ConfigureAwait(false), token);

    /// <inheritdoc />
    public Task<bool> WriteNoResponseAsync(IGattCharacteristic characteristic, byte[] data, CancellationToken token)
        => RunAsync(async () => await WithRetryAsync(() => _client.WriteValueAsync(PathOf(characteristic), data, false, token)).ConfigureAwait(false), token);

    /// <summary>
    /// Path of a characteristic; our own wrapper knows it, foreign implementations are looked up by UUID.
    /// </summary>
    private string PathOf(IGattCharacteristic characteristic)
        => characteristic is LinuxGattCharacteristic own ? own.Path : _paths[characteristic.Uuid];

    /// <summary>
    /// Runs one GATT operation under the per-device lock; failures become "false" (the core treats them as lost writes).
    /// </summary>
    private async Task<bool> RunAsync(Func<Task> operation, CancellationToken token)
    {
        if (_state != BluetoothLEDeviceState.Connected)
        {
            return false;
        }

        try
        {
            await _operations.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        try
        {
            await operation().ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is BlueZException or OperationCanceledException or TimeoutException)
        {
            return false;
        }
        finally
        {
            _operations.Release();
        }
    }

    /// <summary>
    /// Repeats an operation a few times while BlueZ answers "InProgress".
    /// </summary>
    private async Task WithRetryAsync(Func<Task> operation)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await operation().ConfigureAwait(false);
                return;
            }
            catch (BlueZException ex) when (ex.IsInProgress && attempt < MaxInProgressRetries)
            {
                await Task.Delay(RetryDelay).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Same as <see cref="WithRetryAsync(Func{Task})"/> for operations with a result.
    /// </summary>
    private async Task<T> WithRetryAsync<T>(Func<Task<T>> operation)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await operation().ConfigureAwait(false);
            }
            catch (BlueZException ex) when (ex.IsInProgress && attempt < MaxInProgressRetries)
            {
                await Task.Delay(RetryDelay).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Undo a half finished connect (called under the lock).
    /// </summary>
    private async Task CleanUpAfterFailedConnectAsync()
    {
        ReleaseSubscriptions();
        try
        {
            await _client.DisconnectAsync(_devicePath).ConfigureAwait(false);
        }
        catch (BlueZException)
        {
            // nothing to disconnect
        }

        _state = BluetoothLEDeviceState.Disconnected;
    }

    private void ReleaseSubscriptions()
    {
        foreach (var subscription in _subscriptions)
        {
            subscription.Dispose();
        }

        _subscriptions.Clear();
        _paths.Clear();
    }
}
