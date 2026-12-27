using BrickController2.DeviceManagement.MouldKing;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.Protocols;

namespace BrickController2.Droid.PlatformServices.DeviceManagement.MouldKing;

public class MKPlatformService : IMKPlatformService 
{
    // Android advertising sets are non-connectable, so the PDU carries no Flags field
    private const int HeaderOffset = AdvertisingHeaderOffset.WithoutFlags;
    private const int PayloadLength = 24;

    public bool TryGetRfPayload(byte[] rawData, out byte[] rfPayload)
    {
        rfPayload = new byte[PayloadLength];
        int payloadLength = CryptTools.GetRfPayload(MKProtocol.SeedArray, MKProtocol.HeaderArray, rawData, HeaderOffset, MKProtocol.CTXValue1, MKProtocol.CTXValue2, rfPayload);

        // fill rest of array
        for (int index = payloadLength; index < PayloadLength; index++)
        {
            rfPayload[index] = (byte)(index + 1);
        }

        return true;
    }
}
