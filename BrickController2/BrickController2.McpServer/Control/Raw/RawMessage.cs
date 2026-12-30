// Value types of the raw telegram layer.
using System;
using System.Text;

namespace BrickController2.McpServer.Control.Raw;

/// <summary>
/// What a validated raw message does to the device.
/// </summary>
public enum RawKind
{
    /// <summary>
    /// Read request, configuration or anything that does not drive a motor.
    /// </summary>
    Query,

    /// <summary>
    /// Starts a motor movement with a non-zero speed.
    /// </summary>
    Drive,

    /// <summary>
    /// A position (command 3) message: a bounded move to a target. It gets no automatic stop, because any speed (4)
    /// message, including the stop, cancels a running position move on the MKH hubs.
    /// </summary>
    Position,

    /// <summary>
    /// A speed message with all speeds zero (ends a raw drive).
    /// </summary>
    Stop,
}

/// <summary>
/// One complete, validated message that may be sent to a device.
/// </summary>
/// <param name="Bytes">The bytes of the message.</param>
/// <param name="Command">The command character.</param>
/// <param name="Kind">Effect on the motors.</param>
public sealed record RawMessage(byte[] Bytes, char Command, RawKind Kind)
{
    /// <summary>
    /// The message as ASCII text (non printable bytes are shown as hex escapes).
    /// </summary>
    public string Ascii => RawText.Describe(Bytes);
}

/// <summary>
/// A message that the device itself wrote, reassembled from its chunks.
/// </summary>
/// <param name="Timestamp">Time the last chunk was written.</param>
/// <param name="Bytes">The complete message.</param>
/// <param name="Command">The command character.</param>
public sealed record FramedMessage(DateTimeOffset Timestamp, byte[] Bytes, char Command)
{
    /// <summary>
    /// The message as ASCII text.
    /// </summary>
    public string Ascii => RawText.Describe(Bytes);
}

/// <summary>
/// Text helpers for telegrams.
/// </summary>
public static class RawText
{
    /// <summary>
    /// Renders bytes as ASCII, unprintable bytes as <c>\xNN</c>.
    /// </summary>
    /// <param name="bytes">The bytes.</param>
    public static string Describe(byte[] bytes)
    {
        var builder = new StringBuilder(bytes.Length);
        foreach (var b in bytes)
        {
            builder.Append(b is >= 0x20 and <= 0x7E ? ((char)b).ToString() : $"\\x{b:X2}");
        }

        return builder.ToString();
    }
}

/// <summary>
/// A telegram was rejected by the profile; carries the stable error code of the tool.
/// </summary>
public sealed class RawPolicyException : Exception
{
    /// <summary>
    /// Creates the exception.
    /// </summary>
    /// <param name="code">One of the <see cref="ControlErrors"/> codes.</param>
    /// <param name="message">Explanation for the client.</param>
    public RawPolicyException(string code, string message) : base(message)
    {
        Code = code;
    }

    /// <summary>
    /// The error code.
    /// </summary>
    public string Code { get; }
}
