using BrickController2.DeviceManagement.MouldKing;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.Protocols;

namespace BrickController2.Droid.PlatformServices.DeviceManagement.MouldKing;

public class MKPlatformService : IMKPlatformService 
{
    private const int PayloadLength = 24;

    /// <summary>
    /// Advertising settings of the phone; their type decides the header offset of every telegram.
    /// </summary>
    private readonly AdvertisingShaperOptions _shaperOptions;

    /// <summary>
    /// Creates the service.
    /// </summary>
    /// <param name="shaperOptions">the live advertising settings (type of the advertising sets)</param>
    public MKPlatformService(AdvertisingShaperOptions shaperOptions)
    {
        _shaperOptions = shaperOptions;
    }

    public bool TryGetRfPayload(byte[] rawData, out byte[] rfPayload)
    {
        rfPayload = new byte[PayloadLength];
        int payloadLength = CryptTools.GetRfPayload(MKProtocol.SeedArray, MKProtocol.HeaderArray, rawData, AdvertisingHeaderOffset.For(_shaperOptions.AdvertisingType), MKProtocol.CTXValue1, MKProtocol.CTXValue2, rfPayload);

        // fill rest of array
        for (int index = payloadLength; index < PayloadLength; index++)
        {
            rfPayload[index] = (byte)(index + 1);
        }

        return true;
    }
}
