using BrickController2.DeviceManagement.IO;
using BrickController2.PlatformServices.BluetoothLE;
using System;

namespace BrickController2.DeviceManagement.MouldKing;

/// <summary>
/// MK baseclass for devices with one byte per channel
/// </summary>
internal abstract class MKBaseByte : BluetoothAdvertisingDevice
{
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
    /// group to hold the incoming output values for all channels.
    /// Every value is the byte that is sent for that channel (0x80 is the neutral value of an analog channel).
    /// The group is accessed under _outputLock whenever it must be consistent with the channel state or the telegram.
    /// </summary>
    private readonly OutputValuesGroup<byte> _outputValues;

    /// <summary>
    /// byte offset to first channel in _telegram_base
    /// </summary>
    protected readonly int _channelStartOffset;


    protected MKBaseByte(string name, string address, IDeviceRepository deviceRepository, IBluetoothLEService bleService, IMKPlatformService mkPlatformService, IMouldKingDeviceManager mkDeviceManager, int channelStartOffset, ReadOnlySpan<byte> telegram_Connect, ReadOnlySpan<byte> telegram_Base)
        : base(name, address, deviceRepository, bleService)
    {
        _channelStartOffset = channelStartOffset;
        _telegram_Connect = telegram_Connect.ToArray();
        _telegram_Base = telegram_Base.ToArray();
        _mkPlatformService = mkPlatformService;

        // bytes[1] and [2] of both telegrams can be set to a unique appId
        ReadOnlySpan<byte> appId = mkDeviceManager.GetAppId().Span[..2];
        _telegram_Connect[1] = appId[0];
        _telegram_Connect[2] = appId[1];

        _telegram_Base[1] = appId[0];
        _telegram_Base[2] = appId[1];

        _outputValues = new OutputValuesGroup<byte>(NumberOfChannels); // one slot per channel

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
    /// offset to position of first channel in base telegram
    /// </summary>
    protected abstract int BaseTelegram_ChannelStartOffset { get; }

    /// <summary>
    /// Sets the output value for the specified channel.
    /// </summary>
    /// <remarks>The value is processed, the channel state is updated and the resulting byte is stored in the
    /// output values group. The caller must hold <c>_outputLock</c>.</remarks>
    /// <param name="channelNo">The channel number for which the output value is to be set. Must be a valid channel identifier.</param>
    /// <param name="value">The output value to set for the specified channel. The value is processed before being applied.</param>
    /// <returns><see langword="true"/> if the channel's output value was modified; otherwise, <see langword="false"/>.</returns>
    protected bool SetChannelOutput(int channelNo, float value)
    {
        (byte setValue_byte, bool zeroSet) = ProcessChannelValue(channelNo, value);

        UpdateChannelState(channelNo, zeroSet); // set global channel state
        return _outputValues.SetOutput(channelNo, setValue_byte);
    }

    /// <summary>
    /// Updates the global channel state that tells whether the channel is at its zero value.
    /// </summary>
    /// <remarks>Can be overridden by devices where one telegram byte is shared by several channels.</remarks>
    /// <param name="channelNo">The channel number.</param>
    /// <param name="zeroSet"><see langword="true"/> if the channel is at its zero value.</param>
    protected virtual void UpdateChannelState(int channelNo, bool zeroSet)
        => _bluetoothAdvertisingDeviceHandler.SetChannelState(channelNo, zeroSet);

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
    /// Writes the values of all channels into the telegram.
    /// </summary>
    /// <remarks>The default implementation copies one byte per channel, starting at the channel start offset.
    /// Can be overridden by devices that derive the telegram bytes differently from the channel values.</remarks>
    /// <param name="values">The values of all channels.</param>
    /// <param name="telegram">The telegram to write to.</param>
    protected virtual void WriteChannelBytes(ReadOnlySpan<byte> values, Span<byte> telegram)
        => values.CopyTo(telegram[_channelStartOffset..]);

    /// <summary>
    /// This method sets the device to initial state before advertising starts
    /// </summary>
    protected override void InitDevice() => ResetAllChannelsToZero();

    /// <summary>
    /// Disconnects the device and resets the state of all communication channels.
    /// </summary>
    /// <remarks>This method iterates through all available channels and sets their state to inactive.  It
    /// ensures that the device is properly disconnected and all channels are reset.</remarks>
    protected override void DisconnectDevice() => ResetAllChannelsToZero();

    /// <summary>
    /// Converts a floating-point value into a byte representation for an analog channel output.
    /// </summary>
    /// <remarks>The method maps the input value to a byte representation based on predefined ranges for
    /// positive, negative, and zero values. The zero value is represented by a specific byte constant. The caller can
    /// use the returned boolean to determine if the byte corresponds to the zero value.</remarks>
    /// <param name="value">The floating-point value to be converted. Negative values are mapped to the negative range, positive values are
    /// mapped to the positive range, and zero is mapped to a predefined byte.</param>
    /// <returns>A tuple containing the following: <list type="bullet"> <item> <description> A <see cref="byte"/> representing
    /// the byte value for the analog channel output. </description> </item> <item> <description> A <see cref="bool"/>
    /// indicating whether the byte corresponds to the zero value. <see langword="true"/> if the byte represents
    /// zero; otherwise, <see langword="false"/>. </description> </item> </list></returns>
    protected (byte setValue_Byte, bool zeroSet) SetOutput_AnalogChannel(float value)
    {
        if (value < 0)
        {
            float value_abs = Math.Min(0x80, -value * 0x80);
            byte setValue_byte = (byte)Math.Max(0x00, 0x80 - value_abs);

            return (setValue_byte, false);
        }
        else if (value > 0)
        {
            float value_abs = Math.Min(0x80, value * 0x80);
            byte setValue_byte = (byte)Math.Min(0xFF, 0x80 + value_abs);
            return (setValue_byte, false);
        }
        else
        {
            return (0x80, true);
        }
    }

    /// <summary>
    /// Attempts to retrieve the RF payload for the specified telegram type.
    /// </summary>
    /// <remarks>This method delegates the retrieval of the RF payload to the underlying platform
    /// service.</remarks>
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
        else
        {
            lock (_outputLock)
            {
                // The returned span is the group's shared working buffer, so it is copied into the
                // telegram immediately and under the lock. The result is ignored: the telegram is always sent.
                _outputValues.TryGetValues(out var values);
                WriteChannelBytes(values, _telegram_Base);

                return _mkPlatformService.TryGetRfPayload(_telegram_Base, out payload);
            }
        }
    }

    /// <summary>
    /// Resets the value and the output state of all channels to zero.
    /// </summary>
    /// <remarks>The group defaults to 0x00, which is not neutral for an analog channel (0x80). The reset is done
    /// under the lock so that the telegram is never built from the group defaults.</remarks>
    protected void ResetAllChannelsToZero()
    {
        const float zeroValue = 0.0f;

        lock (_outputLock)
        {
            _outputValues.Initialize();

            for (int channelNo = 0; channelNo < NumberOfChannels; channelNo++)
            {
                SetChannelOutput(channelNo, zeroValue);
            }
        }
    }
}
