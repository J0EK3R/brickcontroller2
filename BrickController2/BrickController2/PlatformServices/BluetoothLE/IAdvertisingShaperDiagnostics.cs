// Read-only view of the state of the advertising shaper, for diagnostics (MCP tool advertising_shaper, status pages).

namespace BrickController2.PlatformServices.BluetoothLE
{
    /// <summary>
    /// What the advertising shaper currently does. A snapshot, taken under the lock of the shaper.
    /// </summary>
    /// <param name="Streams">number of started advertising devices (streams)</param>
    /// <param name="NonConnectableSets">number of running non-connectable sets</param>
    /// <param name="ConnectableSets">number of running connectable sets</param>
    /// <param name="SetLimit">number of sets the platform accepted at most so far, null as long as it is unknown</param>
    /// <param name="Multiplexing">true while there are more streams than sets, so the sets are shared in turns</param>
    /// <param name="Overloaded">true while even fair rotation exceeds the repeat budget</param>
    /// <param name="MaxSets">configured upper limit for the number of sets</param>
    /// <param name="DwellMs">configured dwell of a telegram on a set in milliseconds</param>
    public sealed record AdvertisingShaperStatus(
        int Streams,
        int NonConnectableSets,
        int ConnectableSets,
        int? SetLimit,
        bool Multiplexing,
        bool Overloaded,
        int MaxSets,
        int DwellMs);

    /// <summary>
    /// Diagnostics view of an advertising shaper. It only reads; nothing can be changed through it.
    /// </summary>
    public interface IAdvertisingShaperDiagnostics
    {
        /// <summary>
        /// Takes a snapshot of the state of the shaper.
        /// </summary>
        AdvertisingShaperStatus GetStatus();
    }
}
