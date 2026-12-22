using System;
using System.Linq;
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

        public IBluetoothLEAdvertiserDevice? CreateBluetoothLEAdvertiserDevice()
        {
            BluetoothLeAdvertiser? advertiser = _bluetoothAdapter?.BluetoothLeAdvertiser;

            if (advertiser != null)
            {
                // The flag is informative only: on newer Android versions it does not prove that only one set
                // works, so it must not decide whether extra sets are tried. A failing start is the real guard.
                int setCount = BluetoothLEAdvertiserSettings.SetCount;
                _logger.LogInformation("BluetoothAdapter.IsMultipleAdvertisementSupported = {Supported}, trying {SetCount} advertising sets",
                    _bluetoothAdapter?.IsMultipleAdvertisementSupported, setCount);

                var slots = Enumerable.Range(0, setCount)
                    .Select(index => new AdvertisingSetSlot(advertiser, _logger, index))
                    .ToList();

                return new AdvertisingSetGroup(
                    slots,
                    BluetoothLEAdvertiserSettings.StaggerDelay,
                    BluetoothLEAdvertiserSettings.UpdatePacing,
                    _logger);
            }
            else
            {
                return null;
            }
        }
    }
}