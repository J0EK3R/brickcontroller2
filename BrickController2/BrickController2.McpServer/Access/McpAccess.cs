// The complete MCP access (URL + token) as handed to a QR code, and the builder of its JSON payload.
using System.Collections.Generic;
using System.Text.Json;

namespace BrickController2.McpServer.Access;

/// <summary>
/// Outcome of asking for the MCP access.
/// </summary>
public enum McpAccessState
{
    /// <summary>
    /// The access is available, <see cref="McpAccess.Payload"/> is set.
    /// </summary>
    Ok,

    /// <summary>
    /// The server is switched off or not running (yet).
    /// </summary>
    ServerOff,

    /// <summary>
    /// The server runs, but this device has no address another device could use.
    /// </summary>
    NoAddress,
}

/// <summary>
/// The MCP access. A class (not a record) on purpose: a record would print all its members, the token included, in
/// <c>ToString()</c>, which could end up in a log. The payload exists only here until the code is drawn.
/// </summary>
public sealed class McpAccess
{
    private McpAccess(McpAccessState state, string? url, IReadOnlyList<string> otherUrls, string? payload)
    {
        State = state;
        Url = url;
        OtherUrls = otherUrls;
        Payload = payload;
    }

    /// <summary>
    /// Whether an access is available.
    /// </summary>
    public McpAccessState State { get; }

    /// <summary>
    /// The endpoint URL (no token); null unless <see cref="State"/> is <see cref="McpAccessState.Ok"/>.
    /// </summary>
    public string? Url { get; }

    /// <summary>
    /// Endpoint URLs of the other addresses of this device (no token), best first.
    /// </summary>
    public IReadOnlyList<string> OtherUrls { get; }

    /// <summary>
    /// The text for the QR code (contains the token!); null unless <see cref="State"/> is <see cref="McpAccessState.Ok"/>.
    /// </summary>
    public string? Payload { get; }

    /// <summary>
    /// An access without data.
    /// </summary>
    /// <param name="state">Why there is no access (not <see cref="McpAccessState.Ok"/>).</param>
    public static McpAccess Unavailable(McpAccessState state) => new(state, null, [], null);

    /// <summary>
    /// A usable access.
    /// </summary>
    /// <param name="url">Endpoint URL without token.</param>
    /// <param name="otherUrls">Endpoint URLs of other addresses without token.</param>
    /// <param name="payload">The QR text including the token.</param>
    public static McpAccess Available(string url, IReadOnlyList<string> otherUrls, string payload) => new(McpAccessState.Ok, url, otherUrls, payload);

    /// <inheritdoc />
    public override string ToString() => "McpAccess(redacted)";
}

/// <summary>
/// Builds the payload: the usual Claude MCP configuration (<c>mcpServers</c>) for an HTTP server with a bearer token.
/// </summary>
public static class McpAccessBuilder
{
    /// <summary>
    /// Server name in the configuration; the same as in the copied <c>claude mcp add</c> command.
    /// </summary>
    public const string ServerName = "bc2";

    /// <summary>
    /// Creates the compact JSON. The default <see cref="Utf8JsonWriter"/> escaping turns quotes, backslashes, control characters and all non-ASCII characters into escapes, so the payload is pure ASCII (a QR code without an ECI segment, which every scanner reads).
    /// </summary>
    /// <param name="url">Endpoint URL.</param>
    /// <param name="token">The bearer token.</param>
    public static string BuildPayload(string url, string token)
    {
        using var stream = new System.IO.MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("mcpServers");
            writer.WriteStartObject(ServerName);
            writer.WriteString("type", "http");
            writer.WriteString("url", url);
            writer.WriteStartObject("headers");
            writer.WriteString("Authorization", "Bearer " + token);
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }
}
