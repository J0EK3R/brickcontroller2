// Profile of the T...W telegram protocol (MouldKing MKH4 hub).
using System;
using System.Collections.Generic;
using System.Text;

namespace BrickController2.McpServer.Control.Raw;

/// <summary>
/// Grammar: <c>'T' LL C payload 'W'</c> with <c>LL</c> two upper case hex digits (number of payload characters),
/// <c>C</c> the command and payload characters in <c>[0-9A-F+-]</c>. Only complete, well-formed messages are accepted,
/// which is what makes a hidden or fragmented firmware-update command impossible.
/// </summary>
public sealed class TwProfile : IRawProfile
{
    /// <summary>
    /// Largest number of messages per call.
    /// </summary>
    public const int MaxMessages = 4;

    // Commands BrickController2 itself sends plus the read commands.
    private const string AllowedCommands = "134689ABCEFb";
    private readonly TimeSpan _staleAfter;

    /// <summary>
    /// Creates the profile.
    /// </summary>
    /// <param name="staleAfter">Time after which a half written device message counts as abandoned (default 500 ms; tests use a long time).</param>
    public TwProfile(TimeSpan? staleAfter = null)
    {
        _staleAfter = staleAfter ?? TimeSpan.FromMilliseconds(500);
    }

    /// <inheritdoc />
    public string DeviceTypeName => "MKH4";

    /// <inheritdoc />
    public Guid WriteCharacteristic { get; } = Guid.Parse("0000ae3b-0000-1000-8000-00805f9b34fb");

    /// <inheritdoc />
    public int PacketSize => 20;

    /// <inheritdoc />
    public byte[] StopTelegram { get; } = Encoding.ASCII.GetBytes("T14400000000000000000000W");

    /// <inheritdoc />
    public TelegramFramer CreateFramer(TimeProvider time) => new(time, _staleAfter);

    /// <inheritdoc />
    public IReadOnlyList<RawMessage> Validate(byte[] payload)
    {
        if (payload.Length == 0)
        {
            throw Malformed("The telegram is empty.");
        }

        if (payload.Length > RawPayload.MaxBytes)
        {
            throw new RawPolicyException(ControlErrors.PayloadTooLarge, $"At most {RawPayload.MaxBytes} bytes per call.");
        }

        if (payload.Length == 1 && payload[0] == 0x01)
        {
            // The acknowledge byte is the only content that is not a T...W message.
            return [new RawMessage(payload, '\u0001', RawKind.Query)];
        }

        // Belt and braces: the firmware-update telegram is rejected wherever it appears.
        if (Encoding.Latin1.GetString(payload).Contains("T00DW", StringComparison.Ordinal))
        {
            throw Denied('D');
        }

        var messages = new List<RawMessage>();
        var position = 0;
        while (position < payload.Length)
        {
            var message = ReadMessage(payload, ref position);
            messages.Add(message);
            if (messages.Count > MaxMessages)
            {
                throw new RawPolicyException(ControlErrors.PayloadTooLarge, $"At most {MaxMessages} messages per call.");
            }
        }

        return messages;
    }

    // Reads and checks the message that starts at position and moves position behind it.
    private static RawMessage ReadMessage(byte[] data, ref int position)
    {
        if (data[position] != (byte)'T')
        {
            throw Malformed($"Byte {position} must start a message with 'T'.");
        }

        // Header "T LL C": the command is checked as soon as it is readable, even if the rest is broken.
        if (position + 4 > data.Length)
        {
            throw Malformed("The message is too short.");
        }

        var command = (char)data[position + 3];
        if (AllowedCommands.IndexOf(command) < 0)
        {
            throw Denied(command);
        }

        var length = ParseLength(data[position + 1], data[position + 2]);
        var total = 4 + length + 1;
        if (position + total > data.Length || data[position + total - 1] != (byte)'W')
        {
            throw Malformed("The length field does not match the message or the message does not end with 'W'.");
        }

        for (var i = position + 4; i < position + 4 + length; i++)
        {
            if (!IsPayloadChar(data[i]))
            {
                throw Malformed($"Payload character {i - position - 4} is not an upper case hex digit, '+' or '-'.");
            }
        }

        var bytes = data[position..(position + total)];
        position += total;
        return new RawMessage(bytes, command, Classify(command, bytes, length));
    }

    // Speed (4) and position (3) messages have a fixed payload size; the kind decides whether a hold is armed.
    private static RawKind Classify(char command, byte[] message, int length)
    {
        switch (command)
        {
            case '4':
                RequireLength(length, 0x14);
                // Payload: four times flag + 4 hex digits of speed; stopped when every speed field is zero.
                for (var port = 0; port < 4; port++)
                {
                    for (var digit = 1; digit < 5; digit++)
                    {
                        if (message[4 + (port * 5) + digit] != (byte)'0')
                        {
                            return RawKind.Drive;
                        }
                    }
                }

                return RawKind.Stop;
            case '3':
                RequireLength(length, 0x30);
                return RawKind.Drive;
            default:
                return RawKind.Query;
        }
    }

    private static void RequireLength(int actual, int expected)
    {
        if (actual != expected)
        {
            throw Malformed($"This command needs {expected} payload characters.");
        }
    }

    private static int ParseLength(byte high, byte low)
    {
        if (!IsUpperHex(high) || !IsUpperHex(low))
        {
            throw Malformed("The length field must be two upper case hex digits.");
        }

        return (HexValue(high) << 4) | HexValue(low);
    }

    private static bool IsUpperHex(byte b) => b is (>= (byte)'0' and <= (byte)'9') or (>= (byte)'A' and <= (byte)'F');

    private static int HexValue(byte b) => b <= (byte)'9' ? b - '0' : b - 'A' + 10;

    private static bool IsPayloadChar(byte b) => IsUpperHex(b) || b == (byte)'+' || b == (byte)'-';

    private static RawPolicyException Malformed(string text) => new(ControlErrors.MalformedTelegram, text);

    // Explains why a command is never sent.
    private static RawPolicyException Denied(char command)
    {
        var reason = command switch
        {
            'D' => "starts the firmware update mode of the hub",
            '5' => "writes the persistent configuration of the hub",
            'a' => "writes the position counter",
            '2' => "ends the session (use disconnect_device)",
            _ => "is not on the list of allowed commands",
        };
        return new RawPolicyException(ControlErrors.DeniedCommand, $"Command '{command}' {reason}.");
    }
}
