// Rule that maps the advertising type of a set to the position of the manufacturer data in the advertising PDU.

namespace BrickController2.PlatformServices.BluetoothLE
{
    /// <summary>
    /// The payload of the advertising devices (MouldKing, JieStar, CaDA, PowerBox) is whitened for the position of the
    /// manufacturer data in the packet. Android puts a Flags field (3 bytes) in front of the manufacturer data of
    /// connectable sets only, so the position, and with it the payload, depends on the advertising type of the set.
    /// </summary>
    public static class AdvertisingHeaderOffset
    {
        /// <summary>
        /// Position of the manufacturer data (counted from the first byte of the PDU) in a connectable set: Flags field present.
        /// </summary>
        public const int Connectable = 15;

        /// <summary>
        /// Position of the manufacturer data in a scannable or non-connectable set: no Flags field.
        /// </summary>
        public const int WithoutFlags = 12;

        /// <summary>
        /// Returns the header offset to generate a payload with for sets of the given type.
        /// </summary>
        /// <param name="type">advertising type the sets are started with</param>
        /// <returns>15 for connectable sets, 12 for scannable and non-connectable sets</returns>
        public static int For(AdvertisingSetType type) => type == AdvertisingSetType.Connectable ? Connectable : WithoutFlags;
    }
}
