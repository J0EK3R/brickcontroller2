// Position of the manufacturer data inside the advertising PDU, needed to whiten the payloads of the
// MouldKing, JieStar, CaDA and PowerBox devices.

namespace BrickController2.PlatformServices.BluetoothLE
{
    /// <summary>
    /// The payload of these devices is whitened for the byte position it has inside the PDU, so the position must
    /// match what the phone really sends.
    /// </summary>
    public static class AdvertisingHeaderOffset
    {
        /// <summary>
        /// Manufacturer data starts at PDU byte 15: a Flags field (3 bytes) precedes it. Android adds Flags to
        /// connectable advertising only.
        /// </summary>
        public const int WithFlags = 15;

        /// <summary>
        /// Manufacturer data starts at PDU byte 12: no Flags field. Used for all Android advertising sets, because
        /// <c>AdvertisingSetSlot</c> starts them non-connectable and non-scannable (headers 4222 / 421C measured).
        /// Every other Android advertiser (e.g. a fallback with <c>AdvertiseSettings</c>) must also be
        /// non-connectable (<c>SetConnectable(false)</c>), otherwise Flags appear and this value is wrong.
        /// </summary>
        public const int WithoutFlags = 12;
    }
}
