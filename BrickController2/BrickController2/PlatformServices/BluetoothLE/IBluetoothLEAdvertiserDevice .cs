using System;
using System.Threading.Tasks;

namespace BrickController2.PlatformServices.BluetoothLE
{
    /// <summary>
    /// Enumeration for AdvertisingInterval
    /// Min is the fastest advertising rate.
    /// </summary>
    public enum AdvertisingInterval
    {
        /// <summary>
        /// Minimum value for advertising interval.
        /// Fastest advertising rate.
        /// </summary>
        Min,

        /// <summary>
        /// Perform high frequency, low latency advertising, around every 100ms.
        /// </summary>
        Low,

        /// <summary>
        /// Advertise on medium frequency, around every 250ms.
        /// </summary>
        Medium,

        /// <summary>
        /// Advertise on low frequency, around every 1000ms.
        /// </summary>
        High,

        /// <summary>
        /// Maximum value for advertising interval.
        /// Slowest advertising rate.
        /// </summary>
        Max,
    }

    /// <summary>
    /// Enumeration for PowerLevel
    /// </summary>
    public enum TxPowerLevel
    {
        Min,
        UltraLow,
        Low,
        Medium,
        High,
        Max,
    }

    public interface IBluetoothLEAdvertiserDevice :
        IDisposable
    {
        Task StartAdvertiseAsync(AdvertisingInterval advertisingIterval, TxPowerLevel txPowerLevel, ushort manufacturerId, byte[] rawData);

        Task StopAdvertiseAsync();

        Task UpdateAdvertisedDataAsync(ushort manufacturerId, byte[] rawData);

        /// <summary>
        /// Minimum time between two calls of <see cref="UpdateAdvertisedDataAsync"/>.
        /// The default equals the fixed spacing used before this member existed, so platforms
        /// that do not override it keep their behaviour.
        /// </summary>
        TimeSpan MinUpdateInterval => TimeSpan.FromMilliseconds(100);

        /// <summary>
        /// Completes when the data passed to the last <see cref="UpdateAdvertisedDataAsync"/> call has been on air for
        /// at least <paramref name="duration"/>. It is used before advertising is stopped so that the last telegram has
        /// a chance to be sent. The default only waits, which is right for a platform that advertises the data at once;
        /// an implementation that shares advertising sets between devices has to keep the data on its set meanwhile.
        /// The wait can end early if advertising is stopped or the data cannot get on air at all.
        /// </summary>
        Task KeepOnAirAsync(TimeSpan duration) => Task.Delay(duration);

        /// <summary>
        /// true if <see cref="KeepOnAirAsync"/> knows how long the data has really been on air (and completes at once if
        /// that was long enough). The default is false: the data is on air since the update call, so the caller shortens
        /// the wait by the time that has passed since then instead of waiting the full duration every time.
        /// </summary>
        bool TracksTimeOnAir => false;
    }
}
