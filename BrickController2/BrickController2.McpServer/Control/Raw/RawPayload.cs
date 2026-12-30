// Decoding of the ascii / hex arguments of send_raw into bytes.
using System;
using System.Collections.Generic;
using System.Text;
using BrickController2.McpServer.Control.Raw;

namespace BrickController2.McpServer.Control.Raw;

/// <summary>
/// Turns the client's text into bytes. The decoded bytes always go through the same validation, so the hex form is no
/// way around the deny list.
/// </summary>
public static class RawPayload
{
    /// <summary>
    /// Largest number of bytes of one call.
    /// </summary>
    public const int MaxBytes = 128;

    /// <summary>
    /// Decodes the ascii form: printable ASCII (0x20..0x7E) or the single acknowledge character U+0001.
    /// </summary>
    /// <param name="text">The text.</param>
    public static byte[] FromAscii(string text)
    {
        if (text.Length > MaxBytes)
        {
            throw new RawPolicyException(ControlErrors.PayloadTooLarge, $"At most {MaxBytes} bytes per call.");
        }

        var bytes = new byte[text.Length];
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is not (>= (char)0x20 and <= (char)0x7E) && !(c == '\u0001' && text.Length == 1))
            {
                throw new RawPolicyException(ControlErrors.MalformedTelegram, $"Character {i} is not printable ASCII.");
            }

            bytes[i] = (byte)c;
        }

        return bytes;
    }

    /// <summary>
    /// Decodes the hex form. Spaces, colons, dashes and commas are separators and every number may carry a 0x prefix.
    /// </summary>
    /// <param name="text">The hex text.</param>
    public static byte[] FromHex(string text)
    {
        var digits = new StringBuilder();
        var tokens = text.Split([' ', ':', '-', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var token in tokens)
        {
            var t = token.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? token[2..] : token;
            digits.Append(t);
        }

        if (digits.Length % 2 != 0)
        {
            throw new RawPolicyException(ControlErrors.MalformedTelegram, "Hex text has an odd number of digits.");
        }

        if (digits.Length / 2 > MaxBytes)
        {
            throw new RawPolicyException(ControlErrors.PayloadTooLarge, $"At most {MaxBytes} bytes per call.");
        }

        var result = new List<byte>(digits.Length / 2);
        for (var i = 0; i < digits.Length; i += 2)
        {
            if (!byte.TryParse(digits.ToString(i, 2), System.Globalization.NumberStyles.AllowHexSpecifier, null, out var value))
            {
                throw new RawPolicyException(ControlErrors.MalformedTelegram, "Hex text contains a character that is not a hex digit.");
            }

            result.Add(value);
        }

        return [.. result];
    }
}
