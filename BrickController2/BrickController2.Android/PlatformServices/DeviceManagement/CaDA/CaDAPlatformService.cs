using BrickController2.DeviceManagement.CaDA;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.Protocols;

namespace BrickController2.Droid.PlatformServices.DeviceManagement.CaDA;

public class CaDAPlatformService : ICaDAPlatformService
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
    public CaDAPlatformService(AdvertisingShaperOptions shaperOptions)
    {
        _shaperOptions = shaperOptions;
    }

    public bool TryGetRfPayload(byte[] rawData, out byte[] rfPayload)
    {
        rfPayload = new byte[PayloadLength];

        int payloadLength = CryptTools.GetRfPayload(CaDAProtocol.SeedArray, CaDAProtocol.HeaderArray, rawData, AdvertisingHeaderOffset.For(_shaperOptions.AdvertisingType), CaDAProtocol.CTXValue1, CaDAProtocol.CTXValue2, rfPayload);

        return true;
    }
}
