// AdvertisingLifecycleService: clears the kernel's advertising instances at service start and stop.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.Linux.Bluetooth;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BrickController2.Host;

/// <summary>
/// Advertising instances live in the kernel and keep transmitting after the process that created them is gone (the last motor
/// telegram for ever). This service removes the orphans of an earlier run when the host starts and, when the host is stopped
/// in an orderly way, disconnects every device (which sends the neutral telegram) and removes the instances of this process.
/// After a crash (SIGKILL) nothing of this can run: systemd restarts the unit (<c>Restart=on-failure</c>, 3 s) and the
/// start cleanup removes what the dead process left.
/// </summary>
public sealed class AdvertisingLifecycleService : IHostedService
{
    /// <summary>
    /// Time the devices get to send their stop telegram before the instances are removed anyway.
    /// </summary>
    internal static readonly TimeSpan DisconnectBudget = TimeSpan.FromSeconds(5);

    private readonly LinuxBluetoothLEService? _bluetooth;
    private readonly IDeviceManager _devices;
    private readonly ILogger<AdvertisingLifecycleService> _logger;

    /// <summary>
    /// Creates the service.
    /// </summary>
    /// <param name="services">Container; the real Bluetooth service is optional (the simulation has none).</param>
    /// <param name="devices">All devices of the host.</param>
    /// <param name="logger">Logger.</param>
    public AdvertisingLifecycleService(IServiceProvider services, IDeviceManager devices, ILogger<AdvertisingLifecycleService> logger)
    {
        _bluetooth = services.GetService(typeof(LinuxBluetoothLEService)) as LinuxBluetoothLEService;
        _devices = devices;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (_bluetooth is null)
        {
            return;
        }

        try
        {
            var removed = await _bluetooth.RemoveOrphanedInstancesAsync().ConfigureAwait(false);
            if (removed.Count > 0)
            {
                _logger.LogWarning("Removed {Count} advertising instance(s) of an earlier run: {Instances}", removed.Count, string.Join(",", removed));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Clearing the advertising instances at start failed");
        }
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_bluetooth is null)
        {
            return;
        }

        await DisconnectAllAsync().ConfigureAwait(false);
        try
        {
            await _bluetooth.ShutdownAdvertisingAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // e.g. a dead D-Bus connection: the host must still end cleanly (no SIGABRT), so only log
            _logger.LogWarning(ex, "Removing the advertising instances at shutdown failed");
        }
    }

    /// <summary>
    /// Disconnects every device that is not disconnected (also those connected through MCP or MQTT, which the web services
    /// do not know); bounded, a device that hangs cannot hold up the shutdown.
    /// </summary>
    private async Task DisconnectAllAsync()
    {
        var connected = _devices.Devices.Where(d => d.DeviceState != DeviceState.Disconnected).ToList();
        if (connected.Count == 0)
        {
            return;
        }

        try
        {
            await Task.WhenAll(connected.Select(d => d.DisconnectAsync())).WaitAsync(DisconnectBudget).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Not every device could be disconnected before the shutdown");
        }
    }
}
