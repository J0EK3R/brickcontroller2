// NullInfraredService: the Raspberry Pi has no infrared transmitter, so IR (Power Functions) is reported as unsupported.
using System.Threading.Tasks;
using BrickController2.PlatformServices.Infrared;

namespace BrickController2.Linux.Platform;

/// <summary>
/// Infrared service for hosts without an IR transmitter; every capability query answers "not supported".
/// </summary>
public sealed class NullInfraredService : IInfraredService
{
    /// <summary>
    /// Always false: no infrared hardware on the Linux host.
    /// </summary>
    public bool IsInfraredSupported => false;

    /// <summary>
    /// Always false: no carrier frequency can be generated.
    /// </summary>
    /// <param name="carrierFrequency">Requested carrier frequency in Hz.</param>
    public bool IsCarrierFrequencySupported(int carrierFrequency) => false;

    /// <summary>
    /// Does nothing; sending is impossible without hardware.
    /// </summary>
    /// <param name="carrierFrequency">Carrier frequency in Hz (ignored).</param>
    /// <param name="packet">Pulse pattern (ignored).</param>
    public Task SendPacketAsync(int carrierFrequency, int[] packet) => Task.CompletedTask;
}
