using System;
using System.Threading.Tasks;

namespace BrickController2.PlatformServices.BluetoothLE
{
    /// <summary>
    /// One independent advertising set of a platform that supports several of them at the same time.
    /// It contains only what the advertising shaper needs and nothing platform specific.
    /// A slot never restarts itself: if an operation fails the owner decides what happens next.
    /// </summary>
    public interface IAdvertisingSlot : IDisposable
    {
        /// <summary>
        /// true if the set is currently running
        /// </summary>
        bool IsActive { get; }

        /// <summary>
        /// Raised when a running set disappeared without being stopped by the owner (for example the
        /// controller was reset or the adapter was turned off). May be raised on a platform callback thread
        /// and must not be blocked.
        /// </summary>
        event Action<IAdvertisingSlot>? Lost;

        /// <summary>
        /// Name of the last failure status reported by the platform (null if none); diagnostics only.
        /// </summary>
        string? LastFailure => null;

        /// <summary>
        /// Number of callbacks that did not arrive in time (counted since the slot was created); diagnostics only.
        /// </summary>
        int CallbackTimeouts => 0;

        /// <summary>
        /// Callback bookkeeping of this set (null if the platform keeps none); diagnostics only.
        /// </summary>
        AdvertisingSlotCallbackInfo? CallbackInfo => null;

        /// <summary>
        /// Starts the set.
        /// </summary>
        /// <returns>true if the set is running when the method returns</returns>
        Task<bool> StartAsync(AdvertisingInterval advertisingInterval, TxPowerLevel txPowerLevel, ushort manufacturerId, byte[] rawData);

        /// <summary>
        /// Replaces the advertised data of the running set in place.
        /// The slot remembers the data as the newest one: a start callback that arrives late ends up
        /// with the newest data or with a stopped set.
        /// </summary>
        /// <returns>false if the update failed or no set is running</returns>
        Task<bool> UpdateAsync(ushort manufacturerId, byte[] rawData);

        /// <summary>
        /// Stops the set. Safe to call several times. A start callback that arrives afterwards stops its set at once.
        /// </summary>
        Task StopAsync();
    }
}
