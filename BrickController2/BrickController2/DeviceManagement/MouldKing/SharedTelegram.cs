using BrickController2.DeviceManagement.IO;

namespace BrickController2.DeviceManagement.MouldKing;

/// <summary>
/// Wrapper of a telegram payload and the output values it is built from, shared by multiple device instances
/// </summary>
/// <param name="payload">The telegram payload.</param>
/// <param name="channelCount">The number of channels of all instances together (one slot each).</param>
internal sealed class SharedTelegram(byte[] payload, int channelCount)
{
    public byte[] Payload => payload;

    /// <summary>
    /// The output values of all instances, the payload is built from them.
    /// </summary>
    public OutputValuesGroup<byte> Values { get; } = new(channelCount);
}
