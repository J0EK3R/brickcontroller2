// Parser of the broker row text: host, host:port, [ipv6]:port, ws://host[:port][/path] and wss://...
using System;
using System.Globalization;
using System.Linq;

namespace BrickController2.Mqtt.Settings;

/// <summary>
/// A parsed broker address. <see cref="IsWebSocket"/> addresses carry the full URI; plain TCP addresses
/// carry host and port.
/// </summary>
/// <param name="IsWebSocket">Whether the connection uses a WebSocket.</param>
/// <param name="Host">Host name or IP address (without brackets).</param>
/// <param name="Port">TCP port (explicit or the default for the scheme).</param>
/// <param name="Uri">Full URI for WebSocket addresses, otherwise null.</param>
/// <param name="ImpliesTls">True for <c>wss://</c>.</param>
public sealed record MqttBrokerAddress(bool IsWebSocket, string Host, int Port, string? Uri, bool ImpliesTls)
{
    /// <summary>
    /// Default TCP port without TLS.
    /// </summary>
    public const int DefaultPort = 1883;

    /// <summary>
    /// Default TCP port with TLS.
    /// </summary>
    public const int DefaultTlsPort = 8883;

    /// <summary>
    /// Parses the text of the broker row.
    /// </summary>
    /// <param name="text">The text typed by the user.</param>
    /// <param name="tls">Whether the TLS row selected TLS (changes the default port).</param>
    /// <param name="address">The parsed address.</param>
    /// <returns>False when the text is not a usable address.</returns>
    public static bool TryParse(string? text, bool tls, out MqttBrokerAddress address)
    {
        address = null!;
        text = text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        if (text.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) || text.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
        {
            return TryParseWebSocket(text, out address);
        }

        return TryParseTcp(text, tls ? DefaultTlsPort : DefaultPort, out address);
    }

    // ws://host[:port][/path]: the URI parser does the work, the default ports are 80 (ws) and 443 (wss).
    private static bool TryParseWebSocket(string text, out MqttBrokerAddress address)
    {
        address = null!;
        if (!System.Uri.TryCreate(text, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
        {
            return false;
        }

        var secure = uri.Scheme == "wss";
        address = new MqttBrokerAddress(true, uri.Host.Trim('[', ']'), uri.Port, uri.AbsoluteUri, secure);
        return true;
    }

    // host, host:port, [ipv6], [ipv6]:port and a bare ipv6 literal (more than one colon, no brackets).
    private static bool TryParseTcp(string text, int defaultPort, out MqttBrokerAddress address)
    {
        address = null!;
        string host;
        var port = defaultPort;

        if (text.StartsWith('['))
        {
            var close = text.IndexOf(']');
            if (close < 0)
            {
                return false;
            }

            host = text[1..close];
            var rest = text[(close + 1)..];
            if (rest.Length > 0 && !TryParsePort(rest.StartsWith(':') ? rest[1..] : string.Empty, out port))
            {
                return false;
            }
        }
        else if (text.Count(c => c == ':') > 1)
        {
            host = text; // unbracketed IPv6 literal: no port possible
        }
        else if (text.Contains(':'))
        {
            var parts = text.Split(':');
            host = parts[0];
            if (!TryParsePort(parts[1], out port))
            {
                return false;
            }
        }
        else
        {
            host = text;
        }

        if (host.Length == 0 || host.Any(char.IsWhiteSpace) || host.Contains('/'))
        {
            return false;
        }

        address = new MqttBrokerAddress(false, host, port, null, false);
        return true;
    }

    private static bool TryParsePort(string text, out int port)
        => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is >= 1 and <= 65535;
}
