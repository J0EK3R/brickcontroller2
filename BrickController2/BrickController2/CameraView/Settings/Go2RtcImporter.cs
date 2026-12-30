// Reads the stream names of a go2rtc server; the response of /api/streams also holds the sources' credentials,
// so nothing but the names ever leaves this class.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BrickController2.CameraView.Settings;

/// <summary>
/// Why an import failed. Deliberately coarse: no message of the server or of the network stack is passed on.
/// </summary>
public enum Go2RtcImportError
{
    /// <summary>
    /// No error.
    /// </summary>
    None,

    /// <summary>
    /// The address typed by the user cannot be used.
    /// </summary>
    InvalidAddress,

    /// <summary>
    /// The server could not be reached.
    /// </summary>
    Unreachable,

    /// <summary>
    /// The server answered with an HTTP error status (see <see cref="Go2RtcImportResult.HttpStatus"/>).
    /// </summary>
    HttpError,

    /// <summary>
    /// The answer is not a JSON object or is far too large.
    /// </summary>
    BadResponse,
}

/// <summary>
/// Outcome of an import: the stream names or an error.
/// </summary>
/// <param name="Names">Names of the streams (empty on error).</param>
/// <param name="Error">What went wrong, <see cref="Go2RtcImportError.None"/> on success.</param>
/// <param name="HttpStatus">The status code for <see cref="Go2RtcImportError.HttpError"/>.</param>
public sealed record Go2RtcImportResult(IReadOnlyList<string> Names, Go2RtcImportError Error, int? HttpStatus = null);

/// <summary>
/// Fetches <c>/api/streams</c> from go2rtc and extracts only the names of the top-level properties. The values contain
/// the source URLs with user names and passwords: they are skipped by the JSON reader without ever becoming strings,
/// the response buffer is wiped after parsing, and neither a log line nor an exception carries any of it.
/// </summary>
public sealed class Go2RtcImporter
{
    /// <summary>
    /// Default port of go2rtc, used when the address has none.
    /// </summary>
    public const int DefaultPort = 1984;

    private const int MaxResponseBytes = 4 * 1024 * 1024;
    private const int MaxNameLength = 120;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(6);

    private readonly Func<HttpMessageHandler> _handlerFactory;

    /// <summary>
    /// Creates the importer.
    /// </summary>
    /// <param name="handlerFactory">Creates the HTTP handler; the default is a plain-socket handler like the stream reader uses.</param>
    public Go2RtcImporter(Func<HttpMessageHandler>? handlerFactory = null)
    {
        _handlerFactory = handlerFactory ?? (() => new SocketsHttpHandler { ConnectTimeout = RequestTimeout });
    }

    /// <summary>
    /// Turns what the user typed ("host", "host:1984", "http://host:1984/") into the server's base address.
    /// </summary>
    public static bool TryParseBase(string? input, out Uri baseUri)
    {
        baseUri = null!;
        var text = input?.Trim() ?? string.Empty;
        if (text.Length == 0)
        {
            return false;
        }

        if (!text.Contains("://", StringComparison.Ordinal))
        {
            text = "http://" + text;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var parsed) || parsed.Scheme is not ("http" or "https") || string.IsNullOrEmpty(parsed.Host))
        {
            return false;
        }

        // Only scheme, host and port count; a plain http address without port means go2rtc's default port.
        var port = HasExplicitPort(text) || parsed.Scheme == "https" ? parsed.Port : DefaultPort;
        baseUri = new UriBuilder(parsed.Scheme, parsed.Host, port).Uri;
        return true;
    }

    /// <summary>
    /// The stream names that are not in the camera list yet. Matching is by address only, so a renamed or disabled
    /// camera still counts as known: the import neither offers it again nor touches its name or enabled state.
    /// </summary>
    public static List<string> NewStreamNames(Uri baseUri, IEnumerable<string> names, IEnumerable<CameraEntry> known)
    {
        var urls = known.Select(c => c.Url).ToHashSet();
        return names.Where(n => !urls.Contains(BuildStreamUrl(baseUri, n))).ToList();
    }

    /// <summary>
    /// The MJPEG URL of one stream.
    /// </summary>
    public static string BuildStreamUrl(Uri baseUri, string name) =>
        new UriBuilder(baseUri) { Path = "/api/stream.mjpeg", Query = "src=" + Uri.EscapeDataString(name) }.Uri.AbsoluteUri;

    /// <summary>
    /// Loads the stream names from the server.
    /// </summary>
    public async Task<Go2RtcImportResult> LoadStreamNamesAsync(Uri baseUri, CancellationToken token)
    {
        byte[]? buffer = null;
        var length = 0;
        try
        {
            using var client = new HttpClient(_handlerFactory(), true) { Timeout = RequestTimeout };
            var uri = new UriBuilder(baseUri) { Path = "/api/streams", Query = string.Empty }.Uri;
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                // The body is never looked at: an error page may echo anything.
                return new Go2RtcImportResult([], Go2RtcImportError.HttpError, (int)response.StatusCode);
            }

            await using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            (buffer, length) = await ReadLimitedAsync(body, token).ConfigureAwait(false);
            var names = ReadNames(buffer.AsSpan(0, length));
            return names is null ? new Go2RtcImportResult([], Go2RtcImportError.BadResponse) : new Go2RtcImportResult(names, Go2RtcImportError.None);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or InvalidDataException)
        {
            token.ThrowIfCancellationRequested();
            // Only the kind of failure is reported, never the exception text (it may contain the address).
            return new Go2RtcImportResult([], ex is InvalidDataException ? Go2RtcImportError.BadResponse : Go2RtcImportError.Unreachable);
        }
        finally
        {
            if (buffer is not null)
            {
                // The response holds credentials: wipe it before the buffer goes back to the pool.
                Array.Clear(buffer, 0, length);
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    /// <summary>
    /// Extracts the names of the top-level properties of a JSON object, null when the data is not such an object.
    /// Values are skipped token by token; no value is ever converted to a string.
    /// </summary>
    internal static List<string>? ReadNames(ReadOnlySpan<byte> json)
    {
        var names = new List<string>();
        try
        {
            var reader = new Utf8JsonReader(json);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return null;
            }

            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var name = reader.GetString();
                if (IsUsableName(name))
                {
                    names.Add(name!);
                }

                // Skip the value (a nested object with the sources) without reading it.
                reader.Read();
                reader.Skip();
            }

            return reader.TokenType == JsonTokenType.EndObject ? names : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsUsableName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= MaxNameLength && !HasControlCharacter(name);

    private static bool HasControlCharacter(string text)
    {
        foreach (var c in text)
        {
            if (char.IsControl(c))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasExplicitPort(string text)
    {
        // A colon after the scheme separator belongs to the port (IPv6 literals are not supported here).
        var afterScheme = text[(text.IndexOf("://", StringComparison.Ordinal) + 3)..];
        var authority = afterScheme.Split('/', '?', '#')[0];
        return authority.Contains(':', StringComparison.Ordinal);
    }

    /// <summary>
    /// Reads the whole body into a pooled buffer; more than <see cref="MaxResponseBytes"/> is refused.
    /// </summary>
    private static async Task<(byte[] Buffer, int Length)> ReadLimitedAsync(Stream body, CancellationToken token)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        var length = 0;
        try
        {
            while (true)
            {
                if (length == buffer.Length)
                {
                    if (length >= MaxResponseBytes)
                    {
                        throw new InvalidDataException("response too large");
                    }

                    var larger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                    buffer.AsSpan(0, length).CopyTo(larger);
                    Array.Clear(buffer, 0, length);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = larger;
                }

                var read = await body.ReadAsync(buffer.AsMemory(length), token).ConfigureAwait(false);
                if (read == 0)
                {
                    return (buffer, length);
                }

                length += read;
            }
        }
        catch
        {
            Array.Clear(buffer, 0, length);
            ArrayPool<byte>.Shared.Return(buffer);
            throw;
        }
    }
}
