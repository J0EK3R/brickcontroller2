using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.Helpers;

namespace BrickController2.DeviceManagement
{
    /// <summary>
    /// An instance of BluetoothAdvertisingDeviceHandler is coordinating the BluetoothAdvertising 
    /// of one or multiple BluetoothAdvertisingDevices.
    /// BluetoothAdvertisingDevices have to be connected/disconnected and are requesting the 
    /// starting/stopping of the output loop.
    /// If a change of the output data is signalled BluetoothAdvertisingDeviceHandler tries to get
    /// the new data and updates the output of the data being advertised.
    /// </summary>
    internal class BluetoothAdvertisingDeviceHandler
    {
        /// <summary>
        /// Definition of a delegate to get telegram data
        /// </summary>
        public delegate bool TryGetTelegramHandler(bool getConnectTelegram, out byte[] telegramData);

        /// <summary>
        /// object to lock the list handling
        /// </summary>
        private readonly AsyncLock _asyncLock = new AsyncLock();

        /// <summary>
        /// List containing all connected devices
        /// </summary>
        private readonly List<BluetoothAdvertisingDevice> _connectedDeviceList = new List<BluetoothAdvertisingDevice>();

        /// <summary>
        /// List containing all devices in advertising state
        /// </summary>
        private readonly List<BluetoothAdvertisingDevice> _advertisingDeviceList = new List<BluetoothAdvertisingDevice>();

        /// <summary>
        /// reference to bleService object
        /// </summary>
        protected readonly IBluetoothLEService _bleService;

        /// <summary>
        /// minimum spacing between two updates when no advertiser device is available
        /// (same as the default of <see cref="IBluetoothLEAdvertiserDevice.MinUpdateInterval"/>)
        /// </summary>
        private static readonly TimeSpan DefaultMinUpdateInterval = TimeSpan.FromMilliseconds(100);

        /// <summary>
        /// Time the last telegram is kept on air after the flush on stop. A set sends an advertising event only every
        /// 100 - 150 ms (about 136 ms measured on a phone, single gaps up to 400 ms), so the time has to cover
        /// at least two to three events to give the telegram a good chance to be sent before the advertising is stopped.
        /// </summary>
        private static readonly TimeSpan FlushHoldTimeSpan = TimeSpan.FromMilliseconds(350);

        /// <summary>
        /// Upper limit for the whole flush on stop (update call, wait for a free advertising set and hold). It has to be
        /// clearly longer than <see cref="FlushHoldTimeSpan"/>: when the advertising sets are shared between devices the
        /// telegram first waits for its turn on a set (a few dwell times of about 120 ms) and then stays there for the hold.
        /// Stopping never takes longer because of it; the advertiser then still gets its own, bounded stop.
        /// </summary>
        private static readonly TimeSpan FlushTimeout = TimeSpan.FromMilliseconds(1000);

        /// <summary>
        /// timespan after TryGetTelegram is called from output loop to refresh data
        /// </summary>
        private readonly TimeSpan _cyclicDataRefreshTimeSpan = TimeSpan.FromSeconds(2);

        /// <summary>
        /// after this timespan and all channel's values equal to zero the connect telegram is sent
        /// </summary>
        private readonly TimeSpan _reconnectTimeSpan;

        /// <summary>
        /// manufacturerId to advertise
        /// </summary>
        private readonly ushort _manufacturerId;

        /// <summary>
        /// callback to get data
        /// </summary>
        private readonly TryGetTelegramHandler _tryGetTelegram;

        /// <summary>
        /// stopwatch to measure timespan since _allChannelsZero is set to true
        /// </summary>
        private readonly Stopwatch _allZeroStopwatch = Stopwatch.StartNew();

        /// <summary>
        /// A synchronization object used to ensure thread-safe operations when setting the state of all channels.
        /// </summary>
        /// <remarks>This object is intended for use in locking mechanisms to prevent race conditions
        /// during state updates.</remarks>
        private readonly object _lockAllChannelsSetState = new object();

        /// <summary>
        /// task running the cyclic output loop
        /// </summary>
        private Task? _outputTask;

        /// <summary>
        /// CancellationToken to stop the output task
        /// </summary>
        private CancellationTokenSource? _outputTaskTokenSource;

        /// <summary>
        /// The telegram that was handed to the advertiser last, used to find out whether a change is still pending on stop
        /// </summary>
        private volatile byte[]? _lastSentData;

        /// <summary>
        /// <see cref="Stopwatch.GetTimestamp"/> of the moment <see cref="_lastSentData"/> was handed to the advertiser as a
        /// changed telegram (a repeated, identical telegram does not move it). Only used for advertisers that cannot tell
        /// on their own how long the telegram has been on air.
        /// </summary>
        private long _lastChangeTimestamp;

        /// <summary>
        /// BluetoothLEAdvertiserDevice created in ConnectAsync
        /// </summary>
        private IBluetoothLEAdvertiserDevice? _bleAdvertiserDevice;

        /// <summary>
        /// AutoResetEvent to signal changes of values immediately
        /// </summary>
        private AutoResetEvent? _waitForNewData;

        /// <summary>
        /// bitfield representing the set-state of all channels of all instances of the DeviceType handled by this instance.
        /// </summary>
        private int _allChannelsSetState = 0;

        public BluetoothAdvertisingDeviceHandler(IBluetoothLEService bleService, ushort manufacturerId, TryGetTelegramHandler tryGetTelegram, TimeSpan reconnectTimespan)
        {
            _bleService = bleService;
            _manufacturerId = manufacturerId;
            _tryGetTelegram = tryGetTelegram;
            _reconnectTimeSpan = reconnectTimespan;
        }

        public AdvertisingInterval AdvertisingInterval => AdvertisingInterval.Min;
        public TxPowerLevel TxPowerLevel => TxPowerLevel.Max;

        /// <summary>
        /// Updates the state of a specific channel by either setting or resetting its state.
        /// </summary>
        /// <remarks>This method modifies the internal state of the specified channel by either setting or
        /// resetting its corresponding bit. If <paramref name="zeroSet"/> is <see langword="true"/>, the method sets
        /// the bit for the specified channel and checks whether the state of all channels is zero and whether a change
        /// occurred. If <paramref name="zeroSet"/> is <see langword="false"/>, the method resets the bit for the
        /// specified channel and always returns <see langword="false"/>.</remarks>
        /// <param name="specificChannelNo">The zero-based index of the channel to update. Must be a valid channel number.</param>
        /// <param name="zeroSet">A value indicating whether to set (<see langword="true"/>) or reset (<see langword="false"/>) the state of
        /// the specified channel.</param>
        /// <returns><see langword="true"/> if the state of all channels is zero and the state of the specified channel was
        /// successfully changed; otherwise, <see langword="false"/>.</returns>
        public bool SetChannelState(int specificChannelNo, bool zeroSet)
        {
            lock (_lockAllChannelsSetState)
            {
                if (zeroSet)
                {
                    int allChannelsSetState = _allChannelsSetState;

                    // reset the bit for the specificChannelNo in the bitfield
                    _allChannelsSetState &= ~(1 << specificChannelNo);

                    if (_allChannelsSetState == 0 &&                    // new set state of all channels is zero
                        allChannelsSetState != _allChannelsSetState)    // and there was a change
                    {
                        // if all channels are set to zero, reset the stopwatch
                        _allZeroStopwatch.Restart();

                        return true;
                    }
                }
                else
                {
                    // set the bit for the specificChannelNo
                    _allChannelsSetState |= (1 << specificChannelNo);
                }

                return false;
            }
        }

        /// <summary>
        /// Notifies the system that data has changed and triggers any associated processes.
        /// </summary>
        /// <remarks>This method signals the system to immediately proceed with processing outputs that
        /// depend on new data. It resets internal timing mechanisms and ensures that waiting processes are
        /// notified.</remarks>
        public void NotifyDataChanged()
        {
            // signal _waitForNewData to immediately run next loop in ProcessOutputs
            _waitForNewData?.Set();
        }


        /// <summary>
        /// Connects a device to this handler. All devices of the DeviceType share ONE advertiser device: it is created
        /// for the first device that connects and kept until the last device disconnects. A device only becomes "connected"
        /// when an advertiser exists; if the Bluetooth service has none to give (e.g. all advertising sets of the platform
        /// are in use) the call returns false and leaves no trace, so the next attempt asks the service again instead of
        /// reporting a stale "connected".
        /// </summary>
        /// <param name="requestingDevice">The device that wants to connect.</param>
        /// <returns>True when the device is connected and has an advertiser, false when no advertiser could be created.</returns>
        public async Task<bool> TryConnectAsync(BluetoothAdvertisingDevice requestingDevice)
        {
            using (await _asyncLock.LockAsync())
            {
                // check if device is connected already (it can only be in the list when an advertiser exists)
                if (_connectedDeviceList.Contains(requestingDevice))
                {
                    return true;
                }

                // No advertiser yet (first device, or an earlier attempt found none): ask the BLEService for one.
                // This happens BEFORE the device is added to the list, so a failure leaves the handler untouched.
                if (_bleAdvertiserDevice == null)
                {
                    _bleAdvertiserDevice = _bleService?.CreateBluetoothLEAdvertiserDevice();

                    if (_bleAdvertiserDevice == null)
                    {
                        return false;
                    }
                }

                // further devices of the DeviceType simply share the existing advertiser
                _connectedDeviceList.Add(requestingDevice);
                return true;
            }
        }

        public async Task<bool> TryDisconnectAsync(BluetoothAdvertisingDevice requestingDevice)
        {
            using (await _asyncLock.LockAsync())
            {
                // remove device
                if (!_connectedDeviceList.Remove(requestingDevice))
                {
                    // devices wasn't in list - nothing further to do
                    return false;
                }

                _advertisingDeviceList.Remove(requestingDevice);

                // on last remove
                if (_connectedDeviceList.Count == 0)
                {
                    if (_outputTaskTokenSource != null)
                    {
                        await StopOutputTaskInternalAsync();
                    }

                    _bleAdvertiserDevice?.Dispose();
                    _bleAdvertiserDevice = null;
                }

                return true;
            }
        }

        public async Task<bool> StartOutputTaskAsync(BluetoothAdvertisingDevice requestingDevice)
        {
            using (await _asyncLock.LockAsync())
            {
                if (!_connectedDeviceList.Contains(requestingDevice) || // requestingDevice is not connected
                  _advertisingDeviceList.Contains(requestingDevice))    // requestingDevice is added to _advertisingDeviceList already
                {
                    return true; // nothing to do
                }

                // add requestingDevice to _advertisingDeviceList
                _advertisingDeviceList.Add(requestingDevice);

                // on first device added
                if (_advertisingDeviceList.Count == 1)
                {
                    try
                    {
                        if (!await StartOutputTaskInternalAsync())
                        {
                            _advertisingDeviceList.Remove(requestingDevice);
                            return false;
                        }
                    }
                    catch
                    {
                        _advertisingDeviceList.Remove(requestingDevice);
                        throw;
                    }
                }

                return true;
            }
        }

        /// <summary>
        /// stop output loop
        /// </summary>
        public async Task StopOutputTaskAsync(BluetoothAdvertisingDevice requestingDevice)
        {
            using (await _asyncLock.LockAsync())
            {
                if (!_connectedDeviceList.Contains(requestingDevice) || // requestingDevice is not connected
                  !_advertisingDeviceList.Contains(requestingDevice))   // requestingDevice is not added to _advertisingDeviceList
                {
                    return; // nothing to do
                }

                // remove requestingDevice from _advertisingDeviceList
                _advertisingDeviceList.Remove(requestingDevice);

                // after last device removed
                if (_advertisingDeviceList.Count == 0)
                {
                    await StopOutputTaskInternalAsync();

                }
            }
        }

        /// <summary>
        /// start output loop
        /// </summary>
        private Task<bool> StartOutputTaskInternalAsync()
        {
            _outputTaskTokenSource = new CancellationTokenSource();
            CancellationToken token = _outputTaskTokenSource.Token;
            var startupCompletionSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            _outputTask = Task.Run(async () =>
            {
                try
                {
                    if (_bleAdvertiserDevice != null &&
                       _tryGetTelegram(true, out byte[] currentData))
                    {
                        await _bleAdvertiserDevice.StartAdvertiseAsync(AdvertisingInterval, TxPowerLevel, _manufacturerId, currentData);
                        RememberSentData(currentData);

                        _waitForNewData = new(false);
                        startupCompletionSource.TrySetResult(true);

                        await ProcessOutputsAsync(token);
                    }
                    else
                    {
                        startupCompletionSource.TrySetResult(false);
                    }
                }
                catch (TaskCanceledException) // catch this valid exception thrown on cancellation
                {
                    startupCompletionSource.TrySetCanceled(token);
                }
                catch (Exception ex)
                {
                    startupCompletionSource.TrySetException(ex);
                    throw;
                }
            });

            return startupCompletionSource.Task;
        }

        /// <summary>
        /// stop output loop
        /// </summary>
        private async Task StopOutputTaskInternalAsync()
        {
            if (_outputTaskTokenSource != null &&
                _outputTask != null)
            {
                _outputTaskTokenSource.Cancel();

                // signal _waitForNewData to immediately run next loop in ProcessOutputs and check token.IsCancellationRequested
                _waitForNewData?.Set();

                await _outputTask;

                _outputTaskTokenSource.Dispose();
                _outputTaskTokenSource = null;

                _waitForNewData?.Dispose();
                _waitForNewData = null;

                _outputTask = null;

                // the loop has ended, so no update call is in flight any more
                await FlushPendingDataAsync();
            }

            if (_bleAdvertiserDevice != null)
            {
                await _bleAdvertiserDevice.StopAdvertiseAsync();
            }
        }

        /// <summary>
        /// Sends a change that is still pending when the output loop was stopped and keeps it on air for a short time.
        /// Without this the neutral telegram written on disconnect would never leave the device, because the loop
        /// is cancelled before it picks the change up and the receiver would have to rely on its own timeout.
        /// The flush is bounded by <see cref="FlushTimeout"/> and never throws, so the disconnect path cannot be blocked
        /// or broken by it.
        /// </summary>
        private async Task FlushPendingDataAsync()
        {
            IBluetoothLEAdvertiserDevice? advertiserDevice = _bleAdvertiserDevice;
            if (advertiserDevice == null)
            {
                return;
            }

            try
            {
                await FlushCoreAsync(advertiserDevice).WaitAsync(FlushTimeout).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // a failing or hanging update must not prevent the advertising from being stopped
            }
        }

        /// <summary>
        /// Brings the current telegram on its way (if it differs from the last sent one) and then waits until it has been
        /// on air for <see cref="FlushHoldTimeSpan"/>, so it can be sent before the advertising is stopped.
        /// The wait is needed even when the output loop already sent the telegram (usual on disconnect: the loop sends the
        /// neutral telegram just before it is cancelled), so only the update is skipped when nothing is pending.
        /// </summary>
        private async Task FlushCoreAsync(IBluetoothLEAdvertiserDevice advertiserDevice)
        {
            // the connect telegram is not wanted when the device is going away: ask for the normal (neutral) telegram
            if (!_tryGetTelegram(false, out byte[] currentData))
            {
                return;
            }

            // a pending change (also the switch from the connect telegram to the normal one) is sent first
            if (!(_lastSentData?.AsSpan().SequenceEqual(currentData) ?? false))
            {
                await advertiserDevice.UpdateAdvertisedDataAsync(_manufacturerId, currentData).ConfigureAwait(false);
                RememberSentData(currentData);
            }

            TimeSpan hold = GetRemainingHold(advertiserDevice);
            if (hold > TimeSpan.Zero)
            {
                // the advertiser knows when the telegram is really on air (it may have to wait for a shared advertising set first)
                await advertiserDevice.KeepOnAirAsync(hold).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Stores the telegram handed to the advertiser and, if it is a change, the time of the handover.
        /// The output loop and the flush may call it at nearly the same time without a common lock; the worst case is a
        /// hold that is off by one write (the timestamp is written before the data), which is harmless.
        /// </summary>
        private void RememberSentData(byte[] data)
        {
            if (!(_lastSentData?.AsSpan().SequenceEqual(data) ?? false))
            {
                Volatile.Write(ref _lastChangeTimestamp, Stopwatch.GetTimestamp());
            }

            _lastSentData = data;
        }

        /// <summary>
        /// Time the last telegram still has to stay on air before the advertising may be stopped.
        /// An advertiser that tracks the real time on air (<see cref="IBluetoothLEAdvertiserDevice.TracksTimeOnAir"/>)
        /// always gets the full hold and completes it at once if the telegram has been on air long enough; the time since
        /// the handover is no proof there, because the telegram may have waited for a shared advertising set.
        /// For all others the handover is the moment the telegram goes on air, so the time already passed is deducted
        /// and a telegram sent minutes ago does not delay the disconnect.
        /// </summary>
        private TimeSpan GetRemainingHold(IBluetoothLEAdvertiserDevice advertiserDevice)
        {
            if (advertiserDevice.TracksTimeOnAir)
            {
                return FlushHoldTimeSpan;
            }

            TimeSpan sinceChange = Stopwatch.GetElapsedTime(Volatile.Read(ref _lastChangeTimestamp));
            return FlushHoldTimeSpan - sinceChange;
        }

        /// <summary>
        /// Gets the minimum spacing between two updates from the advertiser device.
        /// Negative values of a misbehaving implementation are treated as zero.
        /// </summary>
        /// <returns>the minimum update interval, never negative</returns>
        private TimeSpan GetMinUpdateInterval()
        {
            TimeSpan interval = _bleAdvertiserDevice?.MinUpdateInterval ?? DefaultMinUpdateInterval;
            return interval > TimeSpan.Zero ? interval : TimeSpan.Zero;
        }

        /// <summary>
        /// process output loop to check for new data
        /// </summary>
        /// <param name="token">CancellationToken</param>
        private async Task ProcessOutputsAsync(CancellationToken token)
        {
            bool newDataSignalled = true;
            bool inConnectMode = true;
            bool inConnectModePrevious = false;

            while (!token.IsCancellationRequested)
            {
                // measure how long this round takes so the pacing below only waits for the remaining time
                long roundStart = Stopwatch.GetTimestamp();

                if (_bleAdvertiserDevice != null &&
                    newDataSignalled && // different data is needed
                    _tryGetTelegram(inConnectMode, out byte[] currentData))
                {
                    await _bleAdvertiserDevice.UpdateAdvertisedDataAsync(_manufacturerId, currentData);
                    RememberSentData(currentData);
                    inConnectModePrevious = inConnectMode;
                }

                // prevent loop without sleep: keep the minimum spacing the platform asks for between two updates
                TimeSpan remainingPause = GetMinUpdateInterval() - Stopwatch.GetElapsedTime(roundStart);
                if (remainingPause > TimeSpan.Zero)
                {
                    await Task.Delay(remainingPause, token).ConfigureAwait(false);
                }

                // wait till _newData is signalled or _cyclicDataRefreshTimeSpan has passed
                newDataSignalled = _waitForNewData?.WaitOne(_cyclicDataRefreshTimeSpan) ?? false;

                // if all channels are zero and _reconnectTimeSpan has elapsed
                // then the connect telegram should be sent
                inConnectMode = _allChannelsSetState == 0 &&
                    _allZeroStopwatch.Elapsed > _reconnectTimeSpan;

                // if connectMode is requested and if previous was not a connect telegram
                if (inConnectMode && !inConnectModePrevious)
                {
                    newDataSignalled = true;    // force newDataSignalled
                }
            }
        }
    }
}
