using System;
using System.Threading.Tasks;

namespace BrickController2.PlatformServices.BluetoothLE
{
    /// <summary>
    /// One independent advertising set of a platform that supports several of them at the same time.
    /// It contains only what <see cref="AdvertisingSetGroup"/> needs and nothing platform specific.
    /// </summary>
    public interface IAdvertisingSlot : IDisposable
    {
        /// <summary>
        /// true if the set is currently running
        /// </summary>
        bool IsActive { get; }

        /// <summary>
        /// Raised when the set became active, also when the start callback arrived after <see cref="StartAsync"/>
        /// had already returned (timeout). May be raised on a platform callback thread and must not be blocked.
        /// The set may carry older data than the newest value, so the owner has to bring it up to date.
        /// </summary>
        event Action<IAdvertisingSlot>? Activated;

        /// <summary>
        /// Starts the set.
        /// </summary>
        /// <returns>true if the set is running when the method returns</returns>
        Task<bool> StartAsync(AdvertisingInterval advertisingInterval, TxPowerLevel txPowerLevel, ushort manufacturerId, byte[] rawData);

        /// <summary>
        /// Replaces the advertised data of the set in place.
        /// </summary>
        /// <returns>false if the update failed</returns>
        Task<bool> UpdateAsync(ushort manufacturerId, byte[] rawData);

        /// <summary>
        /// Stops the set. Safe to call several times.
        /// </summary>
        Task StopAsync();
    }
}
