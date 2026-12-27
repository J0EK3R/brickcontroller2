// The two kinds of advertising sets of the shaper and the rule that decides which kind a telegram needs.

using BrickController2.Protocols;

namespace BrickController2.PlatformServices.BluetoothLE
{
    /// <summary>
    /// Kind of an advertising set. A set keeps its kind for its whole life, because the platform cannot change the
    /// connectable property of a running set.
    /// </summary>
    public enum AdvertisingKind
    {
        /// <summary>
        /// Non-connectable, non-scannable set without a Flags field: manufacturer data starts at PDU byte 12
        /// (see <see cref="AdvertisingHeaderOffset.WithoutFlags"/>). The default for all telegrams.
        /// </summary>
        NonConnectable = 0,

        /// <summary>
        /// Connectable (and therefore scannable) legacy set: the platform adds a Flags field in front of the
        /// manufacturer data (see <see cref="AdvertisingHeaderOffset.WithFlags"/>).
        /// </summary>
        Connectable = 1,
    }

    /// <summary>
    /// Decides from the telegram itself which kind of set it needs.
    /// </summary>
    public static class AdvertisingKinds
    {
        /// <summary>
        /// Length of the plain (not whitened) telegram of the CaDA Rev2 encoder.
        /// </summary>
        private const int CaDARev2TelegramLength = 16;

        /// <summary>
        /// Both kinds, in the order the shaper handles them.
        /// </summary>
        public static readonly AdvertisingKind[] All = { AdvertisingKind.NonConnectable, AdvertisingKind.Connectable };

        /// <summary>
        /// A telegram of the CaDA Rev2 encoder (manufacturer id 0xC200 and 16 bytes, the same rule the message encoder
        /// factory uses to tell Rev2 from the scrambled 18 byte telegrams) is not whitened for the PDU position, so the
        /// receiver needs a Flags field in front of it: bench measurements showed that the Rev2 car ignores it
        /// otherwise. Every other telegram is whitened for byte 12 and goes out non-connectable.
        /// </summary>
        /// <param name="manufacturerId">manufacturer id of the telegram</param>
        /// <param name="data">manufacturer data of the telegram</param>
        /// <returns>the kind of set the telegram has to be advertised on</returns>
        public static AdvertisingKind Of(ushort manufacturerId, byte[] data)
            => manufacturerId == CaDAProtocol.ManufacturerID && data.Length == CaDARev2TelegramLength
                ? AdvertisingKind.Connectable
                : AdvertisingKind.NonConnectable;
    }
}
