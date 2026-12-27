namespace BrickController2.DeviceManagement;

/// <summary>
/// One output value for one channel of a device.
/// </summary>
/// <param name="Channel">The channel number.</param>
/// <param name="Value">The output value.</param>
public readonly record struct ChannelOutput(int Channel, float Value);
