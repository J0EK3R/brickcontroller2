// UsbStickLifecycleService: starts the hot plug poll of the USB advertiser stick with the host and ends what it started on the stick.
using System.Threading;
using System.Threading.Tasks;
using BrickController2.Linux.UsbStick;
using Microsoft.Extensions.Hosting;

namespace BrickController2.Host;

/// <summary>
/// Starts <see cref="LinuxStickService"/> when the host starts (the poll only runs when the setting is not Off) and, when the host is stopped
/// in an orderly way, stops the sets of the host on the stick and closes the port. It is registered before the advertising lifecycle
/// service, so it stops after the devices have sent their stop telegrams. After a crash the stick stops advertising by itself
/// when its keep-alive runs out (two seconds), unlike the kernel advertiser.
/// </summary>
public sealed class UsbStickLifecycleService : IHostedService
{
    private readonly LinuxStickService _stick;

    /// <summary>
    /// Creates the service.
    /// </summary>
    /// <param name="stick">The stick service.</param>
    public UsbStickLifecycleService(LinuxStickService stick)
    {
        _stick = stick;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _stick.Start();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => _stick.ShutdownAsync();
}
