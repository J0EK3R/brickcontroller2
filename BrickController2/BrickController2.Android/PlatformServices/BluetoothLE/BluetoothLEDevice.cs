using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Android.Bluetooth;
using Android.Content;
using Android.OS;
using Android.Runtime;
using Java.Util;
using BrickController2.PlatformServices.BluetoothLE;

namespace BrickController2.Droid.PlatformServices.BluetoothLE
{
    public class BluetoothLEDevice : BluetoothGattCallback, IBluetoothLEDevice
    {
        private static readonly UUID? ClientCharacteristicConfigurationUUID = UUID.FromString("00002902-0000-1000-8000-00805f9b34fb");

        /// <summary>
        /// Longest wait for OnCharacteristicWrite after a write without response.
        /// </summary>
        private static readonly TimeSpan WriteNoResponseCallbackTimeout = TimeSpan.FromMilliseconds(500);

        /// <summary>
        /// Longest wait for OnCharacteristicWrite after a write with response (the peer has to answer first).
        /// </summary>
        private static readonly TimeSpan WriteCallbackTimeout = TimeSpan.FromSeconds(5);

        private readonly Context _context;
        private readonly BluetoothAdapter _bluetoothAdapter;
        private readonly object _lock = new object();

        /// <summary>
        /// Admits one characteristic write at a time (with or without response), from the start of the native write
        /// until OnCharacteristicWrite, a timeout or a disconnect ends it.
        /// </summary>
        private readonly SemaphoreSlim _writeGate = new SemaphoreSlim(1, 1);

        private BluetoothDevice? _bluetoothDevice = null;
        private BluetoothGatt? _bluetoothGatt = null;

        private TaskCompletionSource<IEnumerable<IGattService>?>? _connectCompletionSource = null;
        private TaskCompletionSource<byte[]?>? _readCompletionSource = null;
        private TaskCompletionSource<bool>? _writeCompletionSource = null;
        private TaskCompletionSource<bool>? _descriptorWriteCompletionSource = null;

        private Action<Guid, byte[]>? _onCharacteristicChanged = null;
        private Action<IBluetoothLEDevice>? _onDeviceDisconnected = null;

        public BluetoothLEDevice(Context context, BluetoothAdapter bluetoothAdapter, string address)
        {
            _context = context;
            _bluetoothAdapter = bluetoothAdapter;
            Address = address;
        }

        public string Address { get; }
        public BluetoothLEDeviceState State { get; private set; } = BluetoothLEDeviceState.Disconnected;

        public async Task<IEnumerable<IGattService>?> ConnectAndDiscoverServicesAsync(
            bool autoConnect,
            Action<Guid, byte[]> onCharacteristicChanged,
            Action<IBluetoothLEDevice> onDeviceDisconnected,
            CancellationToken token)
        {
            using (token.Register(() =>
            {
                lock (_lock)
                {
                    Disconnect();
                    _connectCompletionSource?.TrySetResult(null);
                }
            }))
            {
                lock (_lock)
                {
                    if (State != BluetoothLEDeviceState.Disconnected)
                    {
                        return null;
                    }

                    _onCharacteristicChanged = onCharacteristicChanged;
                    _onDeviceDisconnected = onDeviceDisconnected;

                    State = BluetoothLEDeviceState.Connecting;

                    _bluetoothDevice = _bluetoothAdapter.GetRemoteDevice(Address);
                    if (_bluetoothDevice is null)
                    {
                        State = BluetoothLEDeviceState.Disconnected;
                        return null;
                    }

                    if (Build.VERSION.SdkInt >= BuildVersionCodes.M)
                    {
                        _bluetoothGatt = _bluetoothDevice.ConnectGatt(_context, autoConnect, this, BluetoothTransports.Le);
                    }
                    else
                    {
                        _bluetoothGatt = _bluetoothDevice.ConnectGatt(_context, autoConnect, this);
                    }

                    if (_bluetoothGatt is null)
                    {
                        _bluetoothDevice.Dispose();
                        _bluetoothDevice = null;
                        State = BluetoothLEDeviceState.Disconnected;
                        return null;
                    }

                    _connectCompletionSource = new TaskCompletionSource<IEnumerable<IGattService>?>(TaskCreationOptions.RunContinuationsAsynchronously);
                }

                var result = await _connectCompletionSource.Task;

                lock (_lock)
                {
                    _connectCompletionSource = null;
                    return result;
                }
            }
        }

        internal void Disconnect()
        {

            _onDeviceDisconnected = null;
            _onCharacteristicChanged = null;

            // a write that waits for its callback fails now, the callback will never arrive
            _writeCompletionSource?.TrySetResult(false);

            if (_bluetoothGatt != null)
            {
                _bluetoothGatt.Disconnect();

                // Android BLE best practice: Refresh the service cache before closing
                // This prevents stale service information from being cached between reconnections
                // The refresh() method is a hidden API, so we use reflection to call it
                try
                {
                    var refreshMethod = _bluetoothGatt.Class?.GetMethod("refresh");
                    refreshMethod?.Invoke(_bluetoothGatt);
                }
                catch
                {
                    // Silently ignore if refresh fails (not critical, but helpful)
                }

                _bluetoothGatt.Close();
                _bluetoothGatt.Dispose();
                _bluetoothGatt = null;

                _bluetoothDevice?.Dispose();
                _bluetoothDevice = null;
            }

            State = BluetoothLEDeviceState.Disconnected;
        }

        public Task DisconnectAsync()
        {
            lock (_lock)
            {
                Disconnect();
            }

            return Task.CompletedTask;
        }

        public Task<bool> EnableNotificationAsync(IGattCharacteristic characteristic, CancellationToken token)
            => SetNotificationAsync(characteristic, enable: true, token);

        public Task<bool> DisableNotificationAsync(IGattCharacteristic characteristic, CancellationToken token)
            => SetNotificationAsync(characteristic, enable: false, token);

        public async Task<bool> SetNotificationAsync(IGattCharacteristic characteristic, bool enable, CancellationToken token)
        {
            using (token.Register(() =>
            {
                lock (_lock)
                {
                    _descriptorWriteCompletionSource?.TrySetResult(false);
                }
            }))

            lock (_lock)
            {
                if (_bluetoothGatt == null || State != BluetoothLEDeviceState.Connected)
                {
                    return false;
                }

                var nativeCharacteristic = ((GattCharacteristic)characteristic).BluetoothGattCharacteristic;
                if (!_bluetoothGatt.SetCharacteristicNotification(nativeCharacteristic, enable))
                {
                    return false;
                }

                var descriptor = nativeCharacteristic.GetDescriptor(ClientCharacteristicConfigurationUUID);
                if (descriptor == null)
                {
                    return false;
                }

#pragma warning disable CA1422 // Validate platform compatibility
                var value = enable ? BluetoothGattDescriptor.EnableNotificationValue! : BluetoothGattDescriptor.DisableNotificationValue!;
                    if (!(descriptor?.SetValue([.. value]) ?? false))
                {
                    return false;
                }
#pragma warning restore CA1422 // Validate platform compatibility

                _descriptorWriteCompletionSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

#pragma warning disable CA1422 // Validate platform compatibility
                if (!(_bluetoothGatt?.WriteDescriptor(descriptor) ?? false))
                {
                    _descriptorWriteCompletionSource = null;
                    return false;
                }
#pragma warning restore CA1422 // Validate platform compatibility
            }

            var result = await _descriptorWriteCompletionSource.Task.ConfigureAwait(false);

            lock (_lock)
            {
                _descriptorWriteCompletionSource = null;
                return result;
            }
        }

        public async Task<byte[]?> ReadAsync(IGattCharacteristic characteristic, CancellationToken token)
        {
            using (token.Register(() =>
            {
                lock (_lock)
                {
                    _readCompletionSource?.TrySetResult(null);
                }
            }))
            {
                lock (_lock)
                {
                    var nativeCharacteristic = ((GattCharacteristic)characteristic).BluetoothGattCharacteristic;

                    _readCompletionSource = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);

                    if (!(_bluetoothGatt?.ReadCharacteristic(nativeCharacteristic) ?? false))
                    {
                        _readCompletionSource = null;
                        return null;
                    }
                }

                var result = await _readCompletionSource.Task;

                lock (_lock)
                {
                    _readCompletionSource = null;
                    return result;
                }
            }
        }

        public Task<bool> WriteAsync(IGattCharacteristic characteristic, byte[] data, CancellationToken token)
            => WriteSerializedAsync(characteristic, data, GattWriteType.Default, WriteCallbackTimeout, token);

        /// <summary>
        /// Writes without response. Android refuses a new WriteCharacteristic while the previous one is not yet
        /// reported by OnCharacteristicWrite, also for writes without response, so the call waits for that callback.
        /// </summary>
        public Task<bool> WriteNoResponseAsync(IGattCharacteristic characteristic, byte[] data, CancellationToken token)
            => WriteSerializedAsync(characteristic, data, GattWriteType.NoResponse, WriteNoResponseCallbackTimeout, token);

        /// <summary>
        /// Starts one native write and waits for its OnCharacteristicWrite callback.
        /// The gate is held until the callback, the timeout or a disconnect, so a second write is never started
        /// while the first one is outstanding and a callback always belongs to the write that is waiting for it.
        /// Returns false if the write was not started, failed, was not confirmed in time or the connection was lost.
        /// A cancelled token only prevents the start; once started the wait is bounded by the timeout.
        /// </summary>
        private async Task<bool> WriteSerializedAsync(IGattCharacteristic characteristic, byte[] data, GattWriteType writeType, TimeSpan callbackTimeout, CancellationToken token)
        {
            if (token.IsCancellationRequested)
            {
                return false;
            }

            try
            {
                await _writeGate.WaitAsync(token).ConfigureAwait(false);
            }
            catch (System.OperationCanceledException)
            {
                return false;
            }

            try
            {
                // checked again: the caller may have waited for the gate while the token was cancelled
                if (token.IsCancellationRequested)
                {
                    return false;
                }

                var pending = StartWrite(characteristic, data, writeType);
                if (pending == null)
                {
                    return false;
                }

                return await WaitForWriteCallbackAsync(pending, callbackTimeout).ConfigureAwait(false);
            }
            finally
            {
                _writeGate.Release();
            }
        }

        /// <summary>
        /// Starts the native write and returns the source that OnCharacteristicWrite completes,
        /// or null if the write was not accepted by Android.
        /// </summary>
        private TaskCompletionSource<bool>? StartWrite(IGattCharacteristic characteristic, byte[] data, GattWriteType writeType)
        {
            lock (_lock)
            {
                if (_bluetoothGatt == null || State != BluetoothLEDeviceState.Connected)
                {
                    return null;
                }

                var nativeCharacteristic = ((GattCharacteristic)characteristic).BluetoothGattCharacteristic;
                nativeCharacteristic.WriteType = writeType;

#pragma warning disable CA1422 // Validate platform compatibility
                if (!(nativeCharacteristic?.SetValue(data) ?? false))
                {
                    return null;
                }
#pragma warning restore CA1422 // Validate platform compatibility

                // armed before the call: the callback may arrive before WriteCharacteristic returns
                var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _writeCompletionSource = pending;

#pragma warning disable CA1422 // Validate platform compatibility
                if (!(_bluetoothGatt?.WriteCharacteristic(nativeCharacteristic) ?? false))
                {
                    _writeCompletionSource = null;
                    return null;
                }
#pragma warning restore CA1422 // Validate platform compatibility

                return pending;
            }
        }

        /// <summary>
        /// Waits (bounded) for the callback of the started write and clears the pending source afterwards.
        /// A timeout returns false: the result is unknown, the callers then do not mark the values as sent
        /// and write them again with the next output cycle (repeating an output command is harmless).
        /// Limitation: the callback carries no write id, so a callback that arrives after the timeout may complete
        /// the next write early. It is ignored if no write is pending.
        /// </summary>
        private async Task<bool> WaitForWriteCallbackAsync(TaskCompletionSource<bool> pending, TimeSpan callbackTimeout)
        {
            try
            {
                return await pending.Task.WaitAsync(callbackTimeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return false;
            }
            finally
            {
                lock (_lock)
                {
                    if (ReferenceEquals(_writeCompletionSource, pending))
                    {
                        _writeCompletionSource = null;
                    }
                }
            }
        }

        public override void OnConnectionStateChange(BluetoothGatt? gatt, [GeneratedEnum] GattStatus status, [GeneratedEnum] ProfileState newState)
        {
            switch (newState)
            {
                case ProfileState.Connecting:
                    break;

                case ProfileState.Connected:
                    lock (_lock)
                    {
                        if (State == BluetoothLEDeviceState.Connecting && status == GattStatus.Success)
                        {
                            State = BluetoothLEDeviceState.Discovering;
                            Task.Run(async () =>
                            {
                                await Task.Delay(750);
                                lock (_lock)
                                {
                                    if (State == BluetoothLEDeviceState.Discovering && _bluetoothGatt != null)
                                    {
                                        if (!_bluetoothGatt.DiscoverServices())
                                        {
                                            Disconnect();
                                            _connectCompletionSource?.TrySetResult(null);
                                        }
                                    }
                                }
                            });
                        }
                        else
                        {
                            Disconnect();
                            _connectCompletionSource?.TrySetResult(null);
                        }
                    }

                    break;

                case ProfileState.Disconnecting:
                    break;

                case ProfileState.Disconnected:
                    lock (_lock)
                    {
                        switch (State)
                        {
                            case BluetoothLEDeviceState.Connecting:
                            case BluetoothLEDeviceState.Discovering:
                                Disconnect();
                                _connectCompletionSource?.TrySetResult(null);
                                break;

                            case BluetoothLEDeviceState.Connected:
                                // Copy the _onDeviceDisconnected callback to call it
                                // in case of an unexpected disconnection
                                var onDeviceDisconnected = _onDeviceDisconnected;

                                Disconnect();
                                onDeviceDisconnected?.Invoke(this);
                                break;

                            default:
                                break;
                        }
                    }

                    break;
            }
        }

        public override void OnServicesDiscovered(BluetoothGatt? gatt, [GeneratedEnum] GattStatus status)
        {
            lock (_lock)
            {
                if (status == GattStatus.Success && State == BluetoothLEDeviceState.Discovering)
                {
                    var services = new List<GattService>();
                    if (gatt?.Services is not null)
                    {
                        foreach (var service in gatt.Services)
                        {
                            var characteristics = new List<GattCharacteristic>();
                            if (service.Characteristics != null)
                            {
                                foreach (var characteristic in service.Characteristics)
                                {
                                    characteristics.Add(new GattCharacteristic(characteristic));
                                }
                            }

                            services.Add(new GattService(service, characteristics));
                        }
                    }

                    State = BluetoothLEDeviceState.Connected;
                    _connectCompletionSource?.TrySetResult(services);
                }
                else
                {
                    Disconnect();
                    _connectCompletionSource?.TrySetResult(null);
                }
            }
        }

        public override void OnCharacteristicRead(BluetoothGatt? gatt, BluetoothGattCharacteristic? characteristic, [GeneratedEnum] GattStatus status)
        {
            lock (_lock)
            {
#pragma warning disable CA1422 // Validate platform compatibility
                _readCompletionSource?.TrySetResult(characteristic?.GetValue());
#pragma warning restore CA1422 // Validate platform compatibility
            }
        }

        public override void OnCharacteristicWrite(BluetoothGatt? gatt, BluetoothGattCharacteristic? characteristic, [GeneratedEnum] GattStatus status)
        {
            lock (_lock)
            {
                _writeCompletionSource?.TrySetResult(status == GattStatus.Success);
            }
        }

        public override void OnDescriptorWrite(BluetoothGatt? gatt, BluetoothGattDescriptor? descriptor, [GeneratedEnum] GattStatus status)
        {
            lock (_lock)
            {
                _descriptorWriteCompletionSource?.TrySetResult(status == GattStatus.Success);
            }
        }

        public override void OnCharacteristicChanged(BluetoothGatt? gatt, BluetoothGattCharacteristic? characteristic)
        {
            lock (_lock)
            {
                var guid = characteristic?.Uuid?.ToGuid();
#pragma warning disable CA1422 // Validate platform compatibility
                var data = characteristic?.GetValue();
#pragma warning restore CA1422 // Validate platform compatibility

                if (guid is not null && data is not null)
                {
                    _onCharacteristicChanged?.Invoke(guid.Value, data);
                }
            }
        }
    }
}