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
using Microsoft.Extensions.Logging;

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

        /// <summary>
        /// Longest time a cancelled connect keeps its GATT client, untouched, waiting for the first result of the
        /// Bluetooth stack. A direct connect to an absent peer reports status 133 after about 5 s on Android 8,
        /// newer versions may take longer. At the bound the client is disconnected and closed; the race of an
        /// early close exists then only if the link comes up in exactly that moment. On Android versions whose own
        /// connect timeout is longer than this bound the client therefore falls back to Disconnect + Close here
        /// (the behaviour before the retirement existed).
        /// </summary>
        private static readonly TimeSpan RetiredGattResultTimeout = TimeSpan.FromSeconds(8);

        /// <summary>
        /// Longest wait for the Disconnected report after a retired client got its link and was disconnected.
        /// Started when the disconnect is requested.
        /// </summary>
        private static readonly TimeSpan RetiredGattDisconnectTimeout = TimeSpan.FromSeconds(2);

        private readonly ILogger<BluetoothLEDevice> _logger;

        /// <summary>
        /// Compares GATT clients by their Java object (stateless, shared by all devices).
        /// </summary>
        private static readonly SameJavaObjectComparer GattComparer = new();

        /// <summary>
        /// Decides what happens to the GATT client of a cancelled connect (the client is "retired", see
        /// <see cref="RetiredGattTracker{T}"/>). Only used under <see cref="_lock"/>.
        /// </summary>
        private readonly RetiredGattTracker<BluetoothGatt> _retiredGatt = new(GattComparer);

        public BluetoothLEDevice(Context context, BluetoothAdapter bluetoothAdapter, string address, ILogger<BluetoothLEDevice> logger)
        {
            _context = context;
            _bluetoothAdapter = bluetoothAdapter;
            Address = address;
            _logger = logger;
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

        internal void Disconnect() => Disconnect(retireWhileConnecting: true);

        /// <summary>
        /// Drops the connection (or the connect attempt) and resets the state. Must be called under <see cref="_lock"/>.
        /// </summary>
        /// <param name="retireWhileConnecting">
        /// True for a cancel by the app: a GATT client that is still connecting is then retired, left untouched
        /// (see <see cref="RetireGatt"/>). False if the stack itself reported the failure of the attempt.
        /// </param>
        private void Disconnect(bool retireWhileConnecting)
        {

            _onDeviceDisconnected = null;
            _onCharacteristicChanged = null;

            // a write that waits for its callback fails now, the callback will never arrive
            _writeCompletionSource?.TrySetResult(false);

            if (_bluetoothGatt != null)
            {
                var gatt = _bluetoothGatt;
                _bluetoothGatt = null;

                if (retireWhileConnecting && State == BluetoothLEDeviceState.Connecting)
                {
                    RetireGatt(gatt);
                }
                else
                {
                    gatt.Disconnect();
                    CloseGatt(gatt);
                }

                _bluetoothDevice?.Dispose();
                _bluetoothDevice = null;
            }

            State = BluetoothLEDeviceState.Disconnected;
        }

        /// <summary>
        /// Refreshes the service cache, closes (unregisters) and disposes a GATT client. Called once per client.
        /// </summary>
        private static void CloseGatt(BluetoothGatt gatt)
        {
            // Android BLE best practice: Refresh the service cache before closing
            // This prevents stale service information from being cached between reconnections
            // The refresh() method is a hidden API, so we use reflection to call it
            try
            {
                var refreshMethod = gatt.Class?.GetMethod("refresh");
                refreshMethod?.Invoke(gatt);
            }
            catch
            {
                // Silently ignore if refresh fails (not critical, but helpful)
            }

            gatt.Close();
            gatt.Dispose();
        }

        /// <summary>
        /// Cancel of a connect that is not finished: the GATT client is retired. NO native call is made on it
        /// (neither Disconnect, which cancels the pending open in the stack, nor Close, which unregisters the
        /// client): if the stack creates the link in the ~0.2 s before it reports it, the client must still be
        /// registered to receive and then end that link, otherwise the link comes up without an owner, is never
        /// disconnected and every later connect to the device fails with status 133.
        /// The client waits in the background for its first result (<see cref="RetiredGattTracker{T}"/> decides
        /// what follows), bounded by <see cref="RetiredGattResultTimeout"/>. The app side is not delayed:
        /// the caller sets the state to Disconnected at once.
        /// The same bound is used for autoConnect: such a connect may stay pending without any result, and the
        /// bound then ends it; the race exists in theory only if a link comes up exactly at that moment.
        /// Must be called under <see cref="_lock"/>; returns at once.
        /// </summary>
        private void RetireGatt(BluetoothGatt gatt)
        {
            _logger.LogDebug("{Address}: connect cancelled, retiring the GATT client without native calls", Address);

            PerformRetiredStep(_retiredGatt.Retire(gatt));
            StartRetiredGattTimer(gatt, RetiredGattPhase.AwaitingResult, RetiredGattResultTimeout);
        }

        /// <summary>
        /// Ends the wait of one phase of a retired client after <paramref name="delay"/>, in the background.
        /// The tracker ignores the timer if the phase is over by then.
        /// </summary>
        private void StartRetiredGattTimer(BluetoothGatt gatt, RetiredGattPhase phase, TimeSpan delay)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(delay).ConfigureAwait(false);
                lock (_lock)
                {
                    var step = _retiredGatt.OnTimeout(gatt, phase);
                    if (step.Action != RetiredGattAction.None)
                    {
                        _logger.LogDebug("{Address}: retired GATT client, no callback in phase {Phase} within {Delay}", Address, phase, delay);
                    }

                    PerformRetiredStep(step);
                }
            });
        }

        /// <summary>
        /// Performs the native call that <see cref="RetiredGattTracker{T}"/> asks for. Must be called under <see cref="_lock"/>.
        /// </summary>
        private void PerformRetiredStep(RetiredGattStep<BluetoothGatt> step)
        {
            switch (step.Action)
            {
                case RetiredGattAction.Disconnect:
                    _logger.LogDebug("{Address}: retired GATT client got its link, disconnecting", Address);
                    step.Handle!.Disconnect();
                    StartRetiredGattTimer(step.Handle, RetiredGattPhase.Disconnecting, RetiredGattDisconnectTimeout);
                    break;

                case RetiredGattAction.DisconnectAndClose:
                    _logger.LogDebug("{Address}: retired GATT client disconnected and closed", Address);
                    step.Handle!.Disconnect();
                    CloseGatt(step.Handle);
                    break;

                case RetiredGattAction.Close:
                    _logger.LogDebug("{Address}: retired GATT client closed", Address);
                    CloseGatt(step.Handle!);
                    break;
            }
        }

        /// <summary>
        /// Returns true if <paramref name="gatt"/> is the client of the current connection attempt.
        /// A callback of any other client (a retired or an already closed one) must not touch the state of
        /// a new attempt. Must be called under <see cref="_lock"/>, which also covers callbacks that arrive
        /// before ConnectGatt returned: they wait for the lock and find the client assigned.
        /// </summary>
        private bool IsCurrentGatt(BluetoothGatt? gatt)
            => gatt is null || (_bluetoothGatt is not null && GattComparer.Equals(gatt, _bluetoothGatt));

        /// <summary>
        /// Compares two BluetoothGatt wrappers by the Java object behind them. Xamarin may hand out a different
        /// managed wrapper for the same Java instance, so reference equality alone is not reliable; the JNI
        /// IsSameObject check is (BluetoothGatt does not override Java equals, it is identity anyway).
        /// </summary>
        private sealed class SameJavaObjectComparer : IEqualityComparer<BluetoothGatt>
        {
            public bool Equals(BluetoothGatt? x, BluetoothGatt? y)
            {
                if (ReferenceEquals(x, y))
                {
                    return true;
                }

                // a disposed wrapper has a zero handle and can not be compared
                if (x is null || y is null || x.Handle == IntPtr.Zero || y.Handle == IntPtr.Zero)
                {
                    return false;
                }

                return JNIEnv.IsSameObject(x.Handle, y.Handle);
            }

            public int GetHashCode(BluetoothGatt obj) => obj.GetHashCode();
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
            // The lock is taken again by the branches below (it is reentrant). A cancel may run between the two
            // locks, but every branch checks State itself, so a callback that arrives after the cancel does nothing.
            lock (_lock)
            {
                if (!IsCurrentGatt(gatt))
                {
                    HandleRetiredGattCallback(gatt, status, newState);
                    return;
                }
            }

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
                                            Disconnect(retireWhileConnecting: false);
                                            _connectCompletionSource?.TrySetResult(null);
                                        }
                                    }
                                }
                            });
                        }
                        else
                        {
                            Disconnect(retireWhileConnecting: false);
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
                                Disconnect(retireWhileConnecting: false);
                                _connectCompletionSource?.TrySetResult(null);
                                break;

                            case BluetoothLEDeviceState.Connected:
                                // Copy the _onDeviceDisconnected callback to call it
                                // in case of an unexpected disconnection
                                var onDeviceDisconnected = _onDeviceDisconnected;

                                Disconnect(retireWhileConnecting: false);
                                onDeviceDisconnected?.Invoke(this);
                                break;

                            default:
                                break;
                        }
                    }

                    break;
            }
        }

        /// <summary>
        /// Handles a connection state callback of a client that is not the current one: a retired client goes
        /// through the tracker, anything else (already closed) is ignored. Must be called under <see cref="_lock"/>.
        /// </summary>
        private void HandleRetiredGattCallback(BluetoothGatt? gatt, GattStatus status, ProfileState newState)
        {
            if (gatt is null || (newState != ProfileState.Connected && newState != ProfileState.Disconnected))
            {
                return;
            }

            var step = _retiredGatt.OnCallback(gatt, connected: newState == ProfileState.Connected, success: status == GattStatus.Success);
            _logger.LogDebug("{Address}: callback {State} (status {Status}) of a retired GATT client, action {Action}", Address, newState, status, step.Action);
            PerformRetiredStep(step);
        }

        public override void OnServicesDiscovered(BluetoothGatt? gatt, [GeneratedEnum] GattStatus status)
        {
            lock (_lock)
            {
                if (!IsCurrentGatt(gatt))
                {
                    return;
                }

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
                    Disconnect(retireWhileConnecting: false);
                    _connectCompletionSource?.TrySetResult(null);
                }
            }
        }

        public override void OnCharacteristicRead(BluetoothGatt? gatt, BluetoothGattCharacteristic? characteristic, [GeneratedEnum] GattStatus status)
        {
            lock (_lock)
            {
                if (!IsCurrentGatt(gatt))
                {
                    return;
                }

#pragma warning disable CA1422 // Validate platform compatibility
                _readCompletionSource?.TrySetResult(characteristic?.GetValue());
#pragma warning restore CA1422 // Validate platform compatibility
            }
        }

        public override void OnCharacteristicWrite(BluetoothGatt? gatt, BluetoothGattCharacteristic? characteristic, [GeneratedEnum] GattStatus status)
        {
            lock (_lock)
            {
                if (!IsCurrentGatt(gatt))
                {
                    return;
                }

                _writeCompletionSource?.TrySetResult(status == GattStatus.Success);
            }
        }

        public override void OnDescriptorWrite(BluetoothGatt? gatt, BluetoothGattDescriptor? descriptor, [GeneratedEnum] GattStatus status)
        {
            lock (_lock)
            {
                if (!IsCurrentGatt(gatt))
                {
                    return;
                }

                _descriptorWriteCompletionSource?.TrySetResult(status == GattStatus.Success);
            }
        }

        public override void OnCharacteristicChanged(BluetoothGatt? gatt, BluetoothGattCharacteristic? characteristic)
        {
            lock (_lock)
            {
                if (!IsCurrentGatt(gatt))
                {
                    return;
                }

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