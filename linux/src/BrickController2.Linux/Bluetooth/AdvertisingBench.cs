// AdvertisingBench: measures how long one advertising data update takes on each available transport (--adv-bench).
using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using BrickController2.Linux.BlueZ;
using BrickController2.PlatformServices.BluetoothLE;

namespace BrickController2.Linux.Bluetooth;

/// <summary>
/// Command line benchmark for the advertising transports. It advertises a dummy manufacturer payload (company id
/// 0xFFFF = "test use") and replaces its data repeatedly, which is what a vendor handler does while a motor is driven.
/// </summary>
public static class AdvertisingBench
{
    /// <summary>
    /// Number of data updates per transport.
    /// </summary>
    private const int Updates = 100;

    /// <summary>
    /// Runs the benchmark and writes one result block per transport.
    /// </summary>
    /// <param name="adapter">Adapter name like hci0.</param>
    /// <param name="output">Where the report goes.</param>
    /// <returns>0 when at least one transport could be measured, otherwise 1.</returns>
    public static async Task<int> RunAsync(string adapter, TextWriter output)
    {
        var client = new BlueZClient(adapter);
        var measured = 0;

        var mgmt = LinuxBluetooth.OpenManagementTransport(adapter);
        measured += await MeasureAsync("mgmt", mgmt, mgmt?.MaxInstances ?? 0, output).ConfigureAwait(false);

        var bluez = await client.HasAdvertisingManagerAsync().ConfigureAwait(false) ? new BlueZAdvertisingTransport(client) : null;
        measured += await MeasureAsync("bluez", bluez, 1, output).ConfigureAwait(false);

        return measured > 0 ? 0 : 1;
    }

    /// <summary>
    /// Measures one transport: the first call starts the instance, the following ones replace its data.
    /// </summary>
    private static async Task<int> MeasureAsync(string name, IAdvertisingTransport? transport, int instance, TextWriter output)
    {
        if (transport is null)
        {
            await output.WriteLineAsync($"{name}: not available").ConfigureAwait(false);
            return 0;
        }

        try
        {
            var data = new byte[20];
            var watch = Stopwatch.StartNew();
            await transport.SetAsync(instance, 0xFFFF, data, AdvertisingInterval.Min, TxPowerLevel.Max).ConfigureAwait(false);
            var start = watch.Elapsed.TotalMilliseconds;

            double total = 0, max = 0;
            for (var i = 0; i < Updates; i++)
            {
                data[0] = (byte)i;
                watch.Restart();
                await transport.SetAsync(instance, 0xFFFF, data, AdvertisingInterval.Min, TxPowerLevel.Max).ConfigureAwait(false);
                var ms = watch.Elapsed.TotalMilliseconds;
                total += ms;
                max = Math.Max(max, ms);
            }

            await transport.RemoveAsync(instance).ConfigureAwait(false);
            await output.WriteLineAsync($"{name}: start {start:F1} ms, {Updates} updates avg {total / Updates:F2} ms, max {max:F2} ms, max instances {transport.MaxInstances}").ConfigureAwait(false);
            return 1;
        }
        catch (Exception ex) when (ex is InvalidOperationException or BlueZException or TimeoutException)
        {
            await output.WriteLineAsync($"{name}: failed - {ex.Message}").ConfigureAwait(false);
            return 0;
        }
    }
}
