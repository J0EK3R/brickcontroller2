using System;
using BrickController2.DeviceManagement.IO;
using BrickController2.PlatformServices.BluetoothLE;

namespace BrickController2.DeviceManagement.MouldKing;

/// <summary>
/// MK baseclass for devices with a nibble per channel
/// </summary>
internal abstract class MKBaseNibble : BluetoothAdvertisingDevice
{
    /// <summary>
    /// offset to position of first channel in base telegram
    /// </summary>
    private const int CHANNEL_START_OFFSET = 3;

    /// <summary>
    /// number of maximal channels in the device type
    /// </summary>
    private const int MAX_CHANNEL_BYTES_PER_INSTANCE = 2;

    /// <summary>
    /// platform specific MouldKing stuff
    /// </summary>
    protected readonly IMKPlatformService _mkPlatformService;

    /// <summary>
    /// Telegram to connect to the device
    /// This telegram is sent on init and on reconnect conditions matching
    /// </summary>
    protected readonly byte[] _telegram_Connect;

    /// <summary>
    /// base telegram
    /// </summary>
    protected readonly byte[] _telegram_Base;

    /// <summary>
    /// group to hold the incoming output values (nibbles) for all channels.
    /// There is one slot per channel; devices sharing one telegram (MK4.0) share one group
    /// and the slot of a channel is its specific channel number.
    /// The base telegram is built from a snapshot of this group in <see cref="TryGetTelegram"/>.
    /// </summary>
    protected readonly OutputValuesGroup<byte> _outputValues;

    /// <summary>
    /// instance number of specific device type
    /// </summary>
    protected readonly int _instanceNo;

    protected MKBaseNibble(string name, string address, IDeviceRepository deviceRepository, IBluetoothLEService bleService, IMKPlatformService mkPlatformService, IMouldKingDeviceManager mkDeviceManager, int instanceNo, ReadOnlySpan<byte> telegram_Connect, ReadOnlySpan<byte> telegram_Base)
        : this(name, address, deviceRepository, bleService, mkPlatformService, mkDeviceManager, instanceNo, telegram_Connect, telegram_Base.ToArray(), null)
    {
    }

    protected MKBaseNibble(string name, string address, IDeviceRepository deviceRepository, IBluetoothLEService bleService, IMKPlatformService mkPlatformService, IMouldKingDeviceManager mkDeviceManager, int instanceNo, ReadOnlySpan<byte> telegram_Connect, SharedTelegram sharedTelegram_Base)
        : this(name, address, deviceRepository, bleService, mkPlatformService, mkDeviceManager, instanceNo, telegram_Connect, sharedTelegram_Base.Payload, sharedTelegram_Base.Values)
    {
    }

    private MKBaseNibble(string name, string address, IDeviceRepository deviceRepository, IBluetoothLEService bleService, IMKPlatformService mkPlatformService, IMouldKingDeviceManager mkDeviceManager, int instanceNo, ReadOnlySpan<byte> telegram_Connect, byte[] telegram_Base, OutputValuesGroup<byte>? sharedOutputValues)
        : base(name, address, deviceRepository, bleService)
    {
        _telegram_Connect = telegram_Connect.ToArray();
        _telegram_Base = telegram_Base;
        _mkPlatformService = mkPlatformService;

        _instanceNo = instanceNo;

        // bytes[1] and [2] of both telegrams can be set to a unique appId
        ReadOnlySpan<byte> appId = mkDeviceManager.GetAppId().Span[..2];
        _telegram_Connect[1] = appId[0];
        _telegram_Connect[2] = appId[1];

        _telegram_Base[1] = appId[0];
        _telegram_Base[2] = appId[1];

        _outputValues = sharedOutputValues ?? new OutputValuesGroup<byte>(NumberOfChannels); // one slot per channel

        // initialize all channels in _outputValues to zero value
        InitDevice();
    }

    /// <summary>
    /// No voltage
    /// </summary>
    public override string BatteryVoltageSign => string.Empty;

    /// <summary>
    /// Sets the output value for the specified channel.
    /// </summary>
    /// <remarks>This method updates the output value for the specified channel and ensures the value is
    /// within the valid range. If the value changes, the method triggers a notification to indicate that data has been
    /// updated.</remarks>
    /// <param name="channelNo">The channel number for which the output value is being set. Must be a valid channel index.</param>
    /// <param name="value">The output value to set. The value will be adjusted if it exceeds the allowable range.</param>
    public override void SetOutput(int channelNo, float value)
    {
        CheckChannel(channelNo);
        value = CutOutputValue(value);

        lock (_outputLock)
        {
            // call the channel specific set function
            bool valueChanged = SetChannelOutput(channelNo, value);

            // check for change
            if (valueChanged)
            {
                _bluetoothAdvertisingDeviceHandler.NotifyDataChanged();
            }
        }
    }

    /// <summary>
    /// Determines whether the specified channel number represents a virtual channel.
    /// </summary>
    /// <remarks>This method can be overridden in a derived class to provide custom logic for identifying
    /// virtual channels. By default, it always returns <see langword="false"/>.</remarks>
    /// <param name="channelNo">The channel number to evaluate.</param>
    /// <returns><see langword="true"/> if the specified channel number is a virtual channel; otherwise, <see langword="false"/>.</returns>
    protected virtual bool IsVirtualChannel(int channelNo) => false;

    /// <summary>
    /// Processes the specified channel value and returns a transformed result.
    /// </summary>
    /// <remarks>The exact transformation logic and conditions for success are determined by the implementing
    /// class.</remarks>
    /// <param name="channelNo">The channel number to process. Must be a non-negative integer.</param>
    /// <param name="value">The input value associated with the channel to be processed.</param>
    /// <returns>A tuple containing the processed result: <list type="bullet"> <item> <description><c>value</c>: A byte
    /// representing the transformed value for the specified channel.</description> </item> <item>
    /// <description><c>flag</c>: A boolean indicating whether the value is marked as zero (<see langword="true"/>) or
    /// not (<see langword="false"/>).</description> </item> </list></returns>
    protected abstract (byte value, bool flag) ProcessChannelValue(int channelNo, float value);

    /// <summary>
    /// Sets the output value for the specified channel.
    /// </summary>
    /// <remarks>The value is processed, the channel state is updated (real channels only) and the resulting
    /// nibble is stored in the output values group. The caller must hold <c>_outputLock</c>.</remarks>
    /// <param name="channelNo">The channel number for which the output value is to be set. Must be a valid channel identifier.</param>
    /// <param name="value">The output value to set for the specified channel. The value is processed before being applied.</param>
    /// <returns><see langword="true"/> if the channel's output value was modified; otherwise, <see langword="false"/>.</returns>
    protected internal bool SetChannelOutput(int channelNo, float value)
    {
        (byte setValue_nibble, bool zeroSet) = ProcessChannelValue(channelNo, value);

        if (!IsVirtualChannel(channelNo))
        {
            _bluetoothAdvertisingDeviceHandler.SetChannelState(GetSpecificChannelNumber(channelNo), zeroSet); // set global channel state
        }

        return StoreValue(channelNo, setValue_nibble);
    }

    /// <summary>
    /// Stores the processed nibble of a channel in the output values group.
    /// </summary>
    /// <remarks>Can be overridden by devices whose telegram nibble depends on more than one slot.</remarks>
    /// <param name="channelNo">The channel number within the current instance.</param>
    /// <param name="setValue_nibble">The processed value of the channel.</param>
    /// <returns><see langword="true"/> if the telegram changes because of the new value; otherwise, <see langword="false"/>.</returns>
    protected virtual bool StoreValue(int channelNo, byte setValue_nibble)
        => _outputValues.SetOutput(GetSpecificChannelNumber(channelNo), setValue_nibble);

    /// <summary>
    /// Returns the nibble that is sent for a slot of the output values group.
    /// </summary>
    /// <remarks>By default this is the stored value itself.</remarks>
    /// <param name="slot">The slot (specific channel number) in the group.</param>
    /// <param name="values">Snapshot of all slots.</param>
    /// <returns>The nibble (0-15) to write into the telegram.</returns>
    protected virtual byte GetTelegramNibble(int slot, ReadOnlySpan<byte> values) => values[slot];

    /// <summary>
    /// This method sets the device to initial state before advertising starts
    /// All channels are initialized with zeroValue.
    /// </summary>
    protected override void InitDevice() => ResetAllChannelsToZero();

    /// <summary>
    /// Disconnects the device and resets the output state of all channels to zero.
    /// </summary>
    /// <remarks>This method ensures that all channels are set to a zero output state during the disconnection
    /// process. It is intended to be called as part of the device's disconnection workflow.</remarks>
    protected override void DisconnectDevice() => ResetAllChannelsToZero();

    /// <summary>
    /// Attempts to retrieve the RF payload for the specified telegram type.
    /// </summary>
    /// <remarks>The base telegram is built from one snapshot of the output values group and then handed to the
    /// underlying platform service.</remarks>
    /// <param name="getConnectTelegram">A boolean value indicating the type of telegram to retrieve.  <see langword="true"/> to retrieve the connect
    /// telegram; <see langword="false"/> to retrieve the base telegram.</param>
    /// <param name="payload">When this method returns, contains the RF payload as a byte array if the operation succeeds; otherwise, <see
    /// langword="null"/>.</param>
    /// <returns><see langword="true"/> if the RF payload was successfully retrieved; otherwise, <see langword="false"/>.</returns>
    protected internal bool TryGetTelegram(bool getConnectTelegram, out byte[] payload)
    {
        if (getConnectTelegram)
        {
            return _mkPlatformService.TryGetRfPayload(_telegram_Connect, out payload);
        }

        // the lock is shared by all instances using the same base telegram and protects the snapshot, which must not be kept
        lock (_telegram_Base)
        {
            _outputValues.TryGetValues(out ReadOnlySpan<byte> values); // the result is irrelevant, the telegram is always sent

            for (int slot = 0; slot < values.Length; slot++)
            {
                WriteNibble(slot, values);
            }

            return _mkPlatformService.TryGetRfPayload(_telegram_Base, out payload);
        }
    }

    /// <summary>
    /// Writes the nibble of a slot into its position in the base telegram. Virtual channels have no position.
    /// </summary>
    /// <param name="slot">The slot (specific channel number) in the group.</param>
    /// <param name="values">Snapshot of all slots.</param>
    private void WriteNibble(int slot, ReadOnlySpan<byte> values)
    {
        int channelNo = slot % NumberOfChannels;
        if (IsVirtualChannel(channelNo))
        {
            return;
        }

        (int byteOffset, bool isLowerNibble) = GetTargetPosition(slot / NumberOfChannels, channelNo);
        byte nibble = (byte)(GetTelegramNibble(slot, values) & 0x0F);
        byte originValue_byte = _telegram_Base[byteOffset];

        // replace only the nibble of this channel, the other nibble belongs to another channel
        _telegram_Base[byteOffset] = isLowerNibble
            ? (byte)((originValue_byte & 0xF0) | nibble)
            : (byte)((originValue_byte & 0x0F) | (nibble << 4));
    }

    /// <summary>
    /// Calculates the target position of a channel of an instance within the base telegram.
    /// </summary>
    /// <remarks>The calculation takes into account the instance number and assumes that each instance
    /// contains a fixed number of bytes for channels. Channels are packed two per byte, with the lower nibble
    /// representing one channel and the upper nibble representing the other.</remarks>
    /// <param name="instanceNo">The zero based instance number of the device type.</param>
    /// <param name="channelNo">The channel number for which the position is calculated. Must be a non-negative integer.</param>
    /// <returns>A tuple containing the byte offset and a boolean indicating whether the target position is in the lower nibble.
    /// <list type="bullet"> <item><description><c>byteOffset</c>: The byte offset within the data structure where the
    /// channel is located.</description></item> <item><description><c>isLowerNibble</c>: <see langword="true"/> if the
    /// channel is in the lower nibble of the byte; otherwise, <see langword="false"/>.</description></item> </list></returns>
    protected virtual (int byteOffset, bool isLowerNibble) GetTargetPosition(int instanceNo, int channelNo)
    {
        // i.e. MK4.0 has 3 instances, each with 2 bytes for channels
        // instance 0: 3..4
        // instance 1: 5..6
        // instance 2: 7..8

        return (
            CHANNEL_START_OFFSET + instanceNo * MAX_CHANNEL_BYTES_PER_INSTANCE + (channelNo >> 1), // div 2 -> 2 channels per byte
            (channelNo & 0x01) == 0x01
        ); 
    }

    /// <summary>
    /// Calculates the absolute channel number based on the specified relative channel number and the instance number.
    /// </summary>
    /// <param name="channelNo">The relative channel number within the current instance. Must be within the valid range for the instance.</param>
    /// <returns>The absolute channel number, combining the instance number and the relative channel number.</returns>
    private int GetSpecificChannelNumber(int channelNo)
    {
        // i.e. MK4.0 has 3 instances, each with 4 channels
        // instance 0:  0.. 3
        // instance 1:  4.. 7
        // instance 2:  8..11
        return _instanceNo * NumberOfChannels + channelNo;
    }

    /// <summary>
    /// Resets the value and the output state of all channels of this instance to zero.
    /// </summary>
    private void ResetAllChannelsToZero()
    {
        const float zeroValue = 0.0f;

        for (int channelNo = 0; channelNo < NumberOfChannels; channelNo++)
        {
            SetChannelOutput(channelNo, zeroValue);
        }
    }
}
