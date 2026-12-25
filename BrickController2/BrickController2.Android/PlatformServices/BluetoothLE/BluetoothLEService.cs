using System;
using System.Threading;
using System.Threading.Tasks;
using Android.Bluetooth;
using Android.Bluetooth.LE;
using Android.Content;
using Android.Content.PM;
using BrickController2.PlatformServices.BluetoothLE;
using Microsoft.Extensions.Logging;

namespace BrickController2.Droid.PlatformServices.BluetoothLE
{
    public class BluetoothLEService : IBluetoothLEService
    {
        private readonly Context _context;
        private readonly BluetoothAdapter? _bluetoothAdapter;
        private readonly ILogger<BluetoothLEService> _logger;

        private bool _isScanning = false;

        /// <summary>
        /// owns the advertising sets of the phone and distributes the telegrams of all advertising devices over them
        /// </summary>
        private readonly AdvertisingShaper _advertisingShaper;

        /// <summary>
        /// Diagnostics view of the advertising shaper (state, counters, runtime tuning), registered for MCP.
        /// </summary>
        public IAdvertisingShaperDiagnostics AdvertisingShaperDiagnostics => _advertisingShaper;
        private readonly AdvertisingShaperOptions _shaperOptions;

        /// <summary>
        /// The live advertising settings (shared with the advertising platform services).
        /// </summary>
        public AdvertisingShaperOptions ShaperOptions => _shaperOptions;

        /// <summary>
        /// number of sets created so far (used in log messages)
        /// </summary>
        private int _advertisingSetCounter;

        public BluetoothLEService(Context context, ILogger<BluetoothLEService> logger)
        {
            _context = context;
            _logger = logger;

            if (context.PackageManager?.HasSystemFeature(PackageManager.FeatureBluetoothLe) ?? false)
            {
                var bluetoothManager = (BluetoothManager?)context.GetSystemService(Context.BluetoothService);
                _bluetoothAdapter = bluetoothManager?.Adapter;
            }
            else
            {
                _bluetoothAdapter = null;
            }

            _shaperOptions = new AdvertisingShaperOptions();
            _advertisingShaper = new AdvertisingShaper(CreateAdvertisingSlot, _shaperOptions, _logger);
        }

        public Task<bool> IsBluetoothLESupportedAsync() => Task.FromResult(_bluetoothAdapter != null);
        public Task<bool> IsBluetoothLEAdvertisingSupportedAsync() => Task.FromResult(_bluetoothAdapter?.BluetoothLeAdvertiser != null);
        public Task<bool> IsBluetoothOnAsync() => Task.FromResult(_bluetoothAdapter?.IsEnabled ?? false);

        public async Task<bool> ScanDevicesAsync(Action<BrickController2.PlatformServices.BluetoothLE.ScanResult> scanCallback, CancellationToken token)
        {
            if (! await IsBluetoothLESupportedAsync() || ! await IsBluetoothOnAsync() || _isScanning)
            {
                return false;
            }

            try
            {
                _isScanning = true;

                return await ScanAsync(scanCallback, token);

            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                _isScanning = false;
            }
        }

        public async Task<IBluetoothLEDevice?> GetKnownDeviceAsync(string address)
        {
            if (! await IsBluetoothLESupportedAsync() || _bluetoothAdapter is null)
            {
                return null;
            }

            return new BluetoothLEDevice(_context, _bluetoothAdapter, address);
        }

        private async Task<bool> ScanAsync(Action<BrickController2.PlatformServices.BluetoothLE.ScanResult> scanCallback, CancellationToken token)
        {
            try
            {
                var leScanner = new BluetoothLEScanner(scanCallback);
                var settingsBuilder = new ScanSettings.Builder()?
                    .SetCallbackType(ScanCallbackType.AllMatches)?
                    .SetScanMode(global::Android.Bluetooth.LE.ScanMode.LowLatency);

                _bluetoothAdapter?.BluetoothLeScanner?.StartScan(null, settingsBuilder?.Build(), leScanner);

                var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using (token.Register(() =>
                {
                    _bluetoothAdapter?.BluetoothLeScanner?.StopScan(leScanner);
                    tcs.TrySetResult(true);
                }))
                {
                    return await tcs.Task;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Creates a stream of the advertising shaper, or null if the phone cannot advertise.
        /// </summary>
        public IBluetoothLEAdvertiserDevice? CreateBluetoothLEAdvertiserDevice()
            => _bluetoothAdapter?.BluetoothLeAdvertiser != null ? _advertisingShaper.CreateStream() : null;

        /// <summary>
        /// Creates one (not yet started) advertising set for the shaper.
        /// </summary>
        private IAdvertisingSlot? CreateAdvertisingSlot()
        {
            BluetoothLeAdvertiser? advertiser = _bluetoothAdapter?.BluetoothLeAdvertiser;

            return advertiser != null
                ? new AdvertisingSetSlot(advertiser, _logger, Interlocked.Increment(ref _advertisingSetCounter), _shaperOptions.StartTimeout, _shaperOptions.AdvertisingIntervalMs, _shaperOptions.AdvertisingType)
                : null;
        }
    }
}
