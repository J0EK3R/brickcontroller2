using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.Protocols;

namespace BrickController2.DeviceManagement.MouldKing;

/// <summary>
/// MK 5.0 Module
/// </summary>
internal class MK5 : MKBaseNibble, IDeviceType<MK5>
{
    public const string Device = "Device";

    private const byte TURRET_UNLOCKED_NIBBLE = 0x00;
    private const byte TURRET_LOCKED_NIBBLE = 0x02;

    /// <summary>
    /// Marker bit in the turret slot (channel 1) of the output values group: set while the turret moves.
    /// Without the marker the slot is 0 and the turret nibble is the lock nibble (slot of channel 4).
    /// </summary>
    private const byte TURRET_MOVING_MARKER = 0x10;

    /// <summary>
    /// Telegram connect to MK5.0
    /// </summary>
    private static readonly byte[] Telegram_Connect = [0xad, APPID, APPID, 0x80, 0x80, 0x80, 0x4f, 0x52];

    /// <summary>
    /// Base Telegram
    /// </summary>
    private static readonly byte[] Telegram_Base = [0x7d, APPID, APPID, 0x00, 0x00, 0x80, 0x80, 0x80, 0x80, 0x82];

    /// <summary>
    /// After this timespan and all channel's values equal to zero the connect telegram is sent
    /// </summary>
    private static readonly TimeSpan ReconnectTimeSpan = TimeSpan.FromSeconds(3);

    public MK5(string name, string address, IDeviceRepository deviceRepository, IBluetoothLEService bleService, IMKPlatformService mkPlatformService, IMouldKingDeviceManager mkDeviceManager)
      : base(name, address, deviceRepository, bleService, mkPlatformService, mkDeviceManager, 0, Telegram_Connect, Telegram_Base)
    {
    }

    public override DeviceType DeviceType => Type;

    public static DeviceType Type => DeviceType.MK5;

    public static string TypeName => "MK 5.0";

    /// <summary>
    /// Gets the number of channels supported by the device
    /// <remarks><list type="bullet">
    /// <item><description>Channel 0..3: real existing channel</description></item> 
    /// <item><description>Channel 4: virtual channel for locking the turret</description></item>
    /// </list></remarks>
    /// </summary>
    public override int NumberOfChannels => 5;

    public override Task<DeviceConnectionResult> ConnectAsync(bool reconnect, Action<Device> onDeviceDisconnected, IEnumerable<ChannelConfiguration> channelConfigurations, bool startOutputProcessing, bool requestDeviceInformation, CancellationToken token)
    {
        _outputValues.SetOutput(4, TURRET_UNLOCKED_NIBBLE); // reset turret lock on connect

        return base.ConnectAsync(reconnect, onDeviceDisconnected, channelConfigurations, startOutputProcessing, requestDeviceInformation, token);
    }

    /// <summary>
    /// ManufacturerId to advertise
    /// </summary>
    protected override ushort ManufacturerId => MKProtocol.ManufacturerID;

    /// <inheritdoc/>>
    protected override BluetoothAdvertisingDeviceHandler GetBluetoothAdvertisingDeviceHandler() =>
        // there is only one instance of MK5.0
        new(_bleService, ManufacturerId, TryGetTelegram, ReconnectTimeSpan);

    /// <summary>
    /// Determines whether the specified channel number corresponds to a virtual channel.
    /// </summary>
    /// <param name="channelNo">The channel number to evaluate.</param>
    /// <returns><see langword="true"/> if the specified channel number is a virtual channel;  otherwise, <see
    /// langword="false"/>. </returns>
    protected override bool IsVirtualChannel(int channelNo) => channelNo == 4;

    /// <summary>
    /// Processes the value for a specified channel and returns the processed result along with a status flag.
    /// </summary>
    /// <remarks>Each channel number corresponds to a specific operation: <list type="bullet">
    /// <item><description>Channel 0: Tracks A + B forward or backward.</description></item> <item><description>Channel
    /// 1: Turret rotation.</description></item> <item><description>Channel 2: Canon shot.</description></item>
    /// <item><description>Channel 3: Turn on the spot.</description></item> <item><description>Channel 4: Virtual
    /// channel for locking the turret.</description></item> </list></remarks>
    /// <param name="channelNo">The channel number to process. Valid values are 0 through 4.</param>
    /// <param name="value">The input value to be processed for the specified channel.</param>
    /// <returns>A tuple containing the processed byte value and a boolean flag indicating the success or status of the
    /// operation.</returns>
    /// <exception cref="ArgumentException">Thrown if <paramref name="channelNo"/> is not within the valid range of 0 through 4.</exception>
    protected override (byte value, bool flag) ProcessChannelValue(int channelNo, float value) => channelNo switch
    {
        0 => ProcessChannelValue_AnalogChannel(value),                    // Tracks A + B forward, backward
        1 => ProcessChannelValue_AnalogChannel_Turret(value),             // Turret rotation
        2 => ProcessChannelValue_Shot(value),                             // shot canon
        3 => ProcessChannelValue_AnalogChannel(value),                    // turn on spot
        4 => ProcessChannelValue_Option_Turret_Lock(value),               // virtual channel: lock turret
        _ => throw new ArgumentException($"Illegal Argument \"{channelNo}\"", nameof(channelNo))
    };

    /// <summary>
    /// Converts a floating-point value into a nibble representation for an analog channel output.
    /// </summary>
    /// <remarks>This method maps the input <paramref name="value"/> to a nibble (4-bit) representation based
    /// on its sign and magnitude. Negative values are scaled using a predefined negative range, positive values are
    /// scaled using a positive range with an offset,  and zero values are represented by a specific nibble
    /// value.</remarks>
    /// <param name="value">The floating-point value to be converted. Negative values, positive values, and zero are handled differently.</param>
    /// <returns>A tuple containing: <list type="bullet"> <item> <description><c>setValue_nibble</c>: The 4-bit nibble
    /// representation of the input value.</description> </item> <item> <description><c>zeroSet</c>: A boolean
    /// indicating whether the input value was zero (<see langword="true"/>) or not (<see
    /// langword="false"/>).</description> </item> </list></returns>
    private static (byte setValue_Nibble, bool zeroSet) ProcessChannelValue_AnalogChannel(float value)
    {
        // MK5: ZEROVALUE_NIBBLE = 0x00, Range_pos_Offset = 0x08
        // value <  0:  7 6 5 4 3 2 1                    RANGE_NEG: 0x07
        // value == 0:                0
        // value >  0:                  9 A B C D E F    range_pos: 0x07

        const byte RANGE_POS_OFFSET = 0x08;
        const int RANGE_POS = 0x07;
        const int RANGE_NEG = 0x07;

        const float MIN_NEG_RANGE_THRESHOLD = -1f / RANGE_NEG;    // Minimum value for negative range
        const float MIN_POS_RANGE_THRESHOLD = 1f / RANGE_POS;     // Minimum value for positive range

        const byte ZEROVALUE_NIBBLE = 0x00;

        if (value <= MIN_NEG_RANGE_THRESHOLD)
        {
            float value_abs = Math.Min(0x07, -value * RANGE_NEG);
            byte setValue_nibble = (byte)(0x0F & (byte)value_abs);

            return (setValue_nibble, false);
        }
        else if (value >= MIN_POS_RANGE_THRESHOLD)
        {
            float value_abs = Math.Min(0x0F, (value * RANGE_POS) + RANGE_POS_OFFSET);
            byte setValue_nibble = (byte)(0x0F & (byte)value_abs);

            return (setValue_nibble, false);
        }
        else
        {
            return (ZEROVALUE_NIBBLE, true);
        }
    }

    /// <summary>
    /// Calculates the stored value and zero-set flag for the analog channel turret based on the specified input value.
    /// </summary>
    /// <remarks>The method processes the input value by inverting it for turret-specific requirements and
    /// calculates the appropriate nibble value based on predefined positive and negative ranges.
    /// A moving turret is stored as the nibble with <see cref="TURRET_MOVING_MARKER"/>, a neutral turret as 0,
    /// because its nibble is the turret lock nibble (see <see cref="GetTelegramNibble"/>).</remarks>
    /// <param name="value">The input value to be processed. Negative values represent the negative range, positive values represent the
    /// positive range,  and zero represents the neutral state.</param>
    /// <returns>A tuple containing: <list type="bullet"> <item> <description><c>setValue_nibble</c>: The value
    /// to be stored for the turret.</description> </item> <item> <description><c>zeroSet</c>: A boolean flag indicating
    /// whether the turret is neutral (<see langword="true"/> if neutral; otherwise,
    /// <see langword="false"/>).</description> </item> </list></returns>
    private static (byte setValue_Nibble, bool zeroSet) ProcessChannelValue_AnalogChannel_Turret(float value)
    {
        // MK5: neutral nibble = 0x00/0x02 (turret lock), RANGE_POS_OFFSET = 0x08
        // value <  0:  7 6 5 4 3 2 1                    RANGE_NEG: 0x07
        // value == 0:                0
        // value >  0:                  9 A B C D E F    RANGE_POS: 0x07

        const byte RANGE_POS_OFFSET = 0x08;
        const int RANGE_POS = 0x07;
        const int RANGE_NEG = 0x07;
        const float MIN_NEG_RANGE_THRESHOLD = -1f / RANGE_NEG;    // Minimum value for negative range
        const float MIN_POS_RANGE_THRESHOLD = 1f / RANGE_POS;     // Minimum value for positive range

        value *= -1; // invert value for turret

        if (value <= MIN_NEG_RANGE_THRESHOLD)
        {
            float value_abs = Math.Min(0x07, -value * RANGE_NEG);
            byte setValue_nibble = (byte)(0x0F & (byte)value_abs);

            return ((byte)(TURRET_MOVING_MARKER | setValue_nibble), false);
        }
        else if (value >= MIN_POS_RANGE_THRESHOLD)
        {
            float value_abs = Math.Min(0x0F, (value * RANGE_POS) + RANGE_POS_OFFSET);
            byte setValue_nibble = (byte)(0x0F & (byte)(value_abs));

            return ((byte)(TURRET_MOVING_MARKER | setValue_nibble), false);
        }
        else
        {
            return (0x00, true); // neutral: the turret nibble is the lock nibble
        }
    }

    /// <summary>
    /// Determines the output value and status for firing a shot based on the provided input.
    /// </summary>
    /// <remarks>The method is designed to control the firing mechanism of a tank. When the input value is
    /// <c>0</c>, the output indicates no firing (<c>0x00</c>), and <c>zeroSet</c> is <see langword="true"/>.  For all
    /// other values, the output indicates a firing action (<c>0x0F</c>), and <c>zeroSet</c> is <see
    /// langword="false"/>.</remarks>
    /// <param name="value">The input value used to determine the output. Must be a floating-point number.</param>
    /// <returns>A tuple containing: <list type="bullet"> <item><description><c>setValue_nibble</c>: A byte representing the
    /// output value. Returns <c>0x00</c> if <paramref name="value"/> is <c>0</c>, or <c>0x0F</c>
    /// otherwise.</description></item> <item><description><c>zeroSet</c>: A boolean indicating whether the input value
    /// was zero. Returns <see langword="true"/> if <paramref name="value"/> is <c>0</c>; otherwise, <see
    /// langword="false"/>.</description></item> </list></returns>
    private static (byte setValue_nibble, bool zeroSet) ProcessChannelValue_Shot(float value)
    {
        const byte ZEROVALUE_NIBBLE = 0x00;
        const byte FIRE_SHOT_NIBBLE = 0x0F;

        if (value == 0)
        {
            return (ZEROVALUE_NIBBLE, true);
        }
        else
        {
            // Tank fires a shot when value is set to 0x0F
            return (FIRE_SHOT_NIBBLE, false);
        }
    }

    /// <summary>
    /// Calculates the stored value of the virtual turret lock channel.
    /// </summary>
    /// <remarks>The lock is stored in its own slot. While the turret is neutral, the lock nibble is sent as the
    /// turret nibble (see <see cref="GetTelegramNibble"/>).</remarks>
    /// <param name="value">A floating-point value representing the desired turret lock state.  A value of <see langword="0"/> unlocks the
    /// turret, while any other value locks the turret.</param>
    /// <returns>A tuple containing the lock nibble and a flag that is not used for a virtual channel.</returns>
    private static (byte setValue_nibble, bool zeroSet) ProcessChannelValue_Option_Turret_Lock(float value)
        => (value == 0 ? TURRET_UNLOCKED_NIBBLE : TURRET_LOCKED_NIBBLE, value == 0);

    /// <summary>
    /// Stores a value; for the turret and the lock the change is the change of the turret nibble on air.
    /// </summary>
    /// <remarks>A lock change while the turret moves, or a turret change from neutral (locked) to a motion
    /// with the same nibble, does not change the telegram and therefore does not count as changed.</remarks>
    protected override bool StoreValue(int channelNo, byte setValue_nibble)
    {
        if (channelNo != 1 && channelNo != 4)
        {
            return base.StoreValue(channelNo, setValue_nibble);
        }

        byte turretNibbleBefore = GetTurretNibble();
        base.StoreValue(channelNo, setValue_nibble);
        return turretNibbleBefore != GetTurretNibble();
    }

    /// <summary>
    /// The turret nibble is the motion nibble, or the lock nibble while the turret is neutral.
    /// </summary>
    protected override byte GetTelegramNibble(int slot, ReadOnlySpan<byte> values)
    {
        if (slot != 1)
        {
            return base.GetTelegramNibble(slot, values);
        }

        return values[1] != 0 ? (byte)(values[1] & 0x0F) : values[4];
    }

    /// <summary>
    /// Gets the turret nibble that is currently stored.
    /// </summary>
    private byte GetTurretNibble()
    {
        // side-effect free read: does not consume a send attempt and does not use the shared snapshot buffer
        Span<byte> values = stackalloc byte[NumberOfChannels];
        _outputValues.CopyValues(values);
        return GetTelegramNibble(1, values);
    }
}
