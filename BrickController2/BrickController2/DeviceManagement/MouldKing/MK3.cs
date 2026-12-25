using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.Protocols;
using System;

namespace BrickController2.DeviceManagement.MouldKing;

/// <summary>
/// MK 3.0 Module
/// </summary>
internal class MK3 : MKBaseByte, IDeviceType<MK3>
{
    public const string Device = "Device";

    /// <summary>
    /// Telegram connect to MK3.0 (switch MK3.0 to Bluetooth mode)
    /// </summary>
    private static readonly byte[] Telegram_Connect = [0xaa, APPID, APPID, 0x00, 0x00, 0x00, 0x00, 0x55];

    /// <summary>
    /// Base Telegram
    /// </summary>
    private static readonly byte[] Telegram_Base_Device = [0x66, APPID, APPID, 0x80, 0x80, 0x80, 0x80, 0x99];

    /// <summary>
    /// after this timespan and all channel's values equal to zero the connect telegram is sent
    /// </summary>
    private static readonly TimeSpan ReconnectTimeSpan = TimeSpan.FromSeconds(3);

    /// <summary>
    /// manufacturerId to advertise
    /// </summary>
    protected override ushort ManufacturerId => MKProtocol.ManufacturerID;

    /// <summary>
    /// offset to position of first channel in base telegram
    /// </summary>
    protected override int BaseTelegram_ChannelStartOffset => 3;

    private bool _function1Enabled;
    private bool _function2Enabled;

    public MK3(string name, string address, IDeviceRepository deviceRepository, IBluetoothLEService bleService, IMKPlatformService mkPlatformService, IMouldKingDeviceManager mkDeviceManager)
      : base(name, address, deviceRepository, bleService, mkPlatformService, mkDeviceManager, 3, MK3.Telegram_Connect, MK3.Telegram_Base_Device)
    {
    }

    public static DeviceType Type => DeviceType.MK3;

    public static string TypeName => "MK 3.0";

    public override DeviceType DeviceType => Type;

    public override int NumberOfChannels => 4;

    /// <summary>
    /// Processes the value for a specified channel and returns the processed result along with a status flag.
    /// </summary>
    /// <returns>A tuple containing the processed byte value and a boolean flag indicating the success or status of the
    /// operation.</returns>
    /// <exception cref="ArgumentException">Thrown if <paramref name="channelNo"/> is not within the valid range of 0 through 3.</exception>
    protected override (byte value, bool flag) ProcessChannelValue(int channelNo, float value) => channelNo switch
    {
        0 => SetOutput_AnalogChannel(value),
        1 => SetOutput_AnalogChannel(value),
        2 => SetOutput_Function1Channel(value),
        3 => SetOutput_Function2Channel(value),
        _ => throw new ArgumentException($"Illegal Argument \"{channelNo}\"", nameof(channelNo))
    };

    /// <summary>
    /// Get or create BluetoothAdvertisingDeviceHandler
    /// </summary>
    /// <returns>Instance of BluetoothAdvertisingDeviceHandler</returns>
    protected override BluetoothAdvertisingDeviceHandler GetBluetoothAdvertisingDeviceHandler()
    {
        // MK3.0 needs a BluetoothAdvertiser per module
        return new BluetoothAdvertisingDeviceHandler(_bleService, ManufacturerId, TryGetTelegram, MK3.ReconnectTimeSpan);
    }

    /// <summary>
    /// Function 1 channel: stores 1 (enabled) or 0 (disabled) in the output values group.
    /// </summary>
    private (byte setValue_Byte, bool zeroSet) SetOutput_Function1Channel(float value)
    {
        _function1Enabled = value != 0;

        return (_function1Enabled ? (byte)1 : (byte)0, !(_function1Enabled || _function2Enabled));
    }

    /// <summary>
    /// Function 2 channel: stores 1 (enabled) or 0 (disabled) in the output values group.
    /// </summary>
    private (byte setValue_Byte, bool zeroSet) SetOutput_Function2Channel(float value)
    {
        _function2Enabled = value != 0;

        return (_function2Enabled ? (byte)1 : (byte)0, !(_function1Enabled || _function2Enabled));
    }

    /// <summary>
    /// Both function channels share the zero state, so it is set for both of them.
    /// </summary>
    protected override void UpdateChannelState(int channelNo, bool zeroSet)
    {
        if (channelNo >= 2)
        {
            _bluetoothAdvertisingDeviceHandler.SetChannelState(2, zeroSet);
            _bluetoothAdvertisingDeviceHandler.SetChannelState(3, zeroSet);
        }
        else
        {
            base.UpdateChannelState(channelNo, zeroSet);
        }
    }

    /// <summary>
    /// Copies the two analog channels and derives the two function bytes from both function flags,
    /// so that the function bytes always belong to the same snapshot of the values.
    /// </summary>
    protected override void WriteChannelBytes(ReadOnlySpan<byte> values, Span<byte> telegram)
    {
        values[..2].CopyTo(telegram[_channelStartOffset..]);

        bool function1 = values[2] != 0;
        bool function2 = values[3] != 0;

        byte functionByte = 0x80;
        if (function1 || function2)
        {
            functionByte = (byte)((function1 ? 0xf0 : 0x00) | (function2 ? 0x0f : 0x00));
        }

        telegram[_channelStartOffset + 2] = functionByte;
        telegram[_channelStartOffset + 3] = functionByte;
    }
}
