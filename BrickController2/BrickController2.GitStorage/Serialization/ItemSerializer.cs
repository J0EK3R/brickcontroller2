// Turns creations and sequences into the deterministic repository text and back; computes git blob hashes.
using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using BrickController2.CreationManagement;
using BrickController2.CreationManagement.Sharing;
using BrickController2.GitStorage.Layout;
using Newtonsoft.Json;

namespace BrickController2.GitStorage.Serialization;

/// <summary>
/// The file format is the existing sharing JSON (<c>{"ct":"bc2c","p":{...}}</c>), written readable (indented with
/// two spaces, LF line endings, UTF-8 without BOM, one trailing newline) so git diffs are useful and the bytes are
/// deterministic. Reading accepts the readable form as well as the compact gzip form of the sharing code.
/// </summary>
public sealed class ItemSerializer
{
    private readonly ISharingManager<Creation> _creations;
    private readonly ISharingManager<Sequence> _sequences;

    /// <summary>
    /// Creates the serializer.
    /// </summary>
    /// <param name="creations">Sharing manager of creations.</param>
    /// <param name="sequences">Sharing manager of sequences.</param>
    public ItemSerializer(ISharingManager<Creation> creations, ISharingManager<Sequence> sequences)
    {
        _creations = creations;
        _sequences = sequences;
    }

    /// <summary>
    /// Serializes a creation or a sequence into the repository text.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <returns>The file content (always ends with one newline).</returns>
    public async Task<string> SerializeAsync(IShareable item)
    {
        var json = item switch
        {
            Creation creation => await _creations.ShareAsync(creation, compact: false),
            Sequence sequence => await _sequences.ShareAsync(sequence, compact: false),
            _ => throw new ArgumentException("Only creations and sequences can be stored.", nameof(item)),
        };

        return Canonicalize(json);
    }

    /// <summary>
    /// The text the share page shows as QR code: the compact (gzip + base64) share string of the item.
    /// </summary>
    /// <param name="item">The item.</param>
    public async Task<string> ShareTextAsync(IShareable item)
        => item switch
        {
            Creation creation => await _creations.ShareAsync(creation),
            Sequence sequence => await _sequences.ShareAsync(sequence),
            _ => throw new ArgumentException("Only creations and sequences can be stored.", nameof(item)),
        };

    /// <summary>
    /// Re-writes a JSON text in the canonical form (indented, key order unchanged, LF, trailing newline).
    /// Numbers and dates are copied as they are written, nothing is reinterpreted.
    /// </summary>
    /// <param name="json">Any JSON text.</param>
    public static string Canonicalize(string json)
    {
        using var reader = new JsonTextReader(new StringReader(json))
        {
            // keep numbers exactly as written (decimal parsing does not round 0.1 the way double formatting may)
            FloatParseHandling = FloatParseHandling.Decimal,
            DateParseHandling = DateParseHandling.None,
        };

        var builder = new StringBuilder();
        using (var stringWriter = new StringWriter(builder, CultureInfo.InvariantCulture) { NewLine = "\n" })
        using (var writer = new JsonTextWriter(stringWriter) { Formatting = Formatting.Indented, Indentation = 2, IndentChar = ' ' })
        {
            writer.WriteToken(reader);
        }

        return builder.Append('\n').ToString();
    }

    /// <summary>
    /// Parses file content read from the repository into a creation.
    /// </summary>
    /// <param name="text">File content (BOM tolerated).</param>
    /// <exception cref="InvalidOperationException">The text is not a valid creation.</exception>
    public Creation ParseCreation(string text) => Parse(() => _creations.Import(StripBom(text)));

    /// <summary>
    /// Parses file content read from the repository into a sequence.
    /// </summary>
    /// <param name="text">File content (BOM tolerated).</param>
    /// <exception cref="InvalidOperationException">The text is not a valid sequence.</exception>
    public Sequence ParseSequence(string text) => Parse(() => _sequences.Import(StripBom(text)));

    /// <summary>
    /// The git blob hash of a text: SHA-1 of <c>"blob &lt;length&gt;\0"</c> followed by the UTF-8 bytes. Computed locally so
    /// local content can be compared with the repository's blob hash without downloading anything.
    /// </summary>
    /// <param name="text">File content.</param>
    /// <returns>Lower-case hex hash.</returns>
    public static string BlobSha(string text) => BlobSha(new UTF8Encoding(false).GetBytes(text));

    /// <summary>
    /// The git blob hash of raw bytes.
    /// </summary>
    /// <param name="content">File bytes.</param>
    /// <returns>Lower-case hex hash.</returns>
    public static string BlobSha(byte[] content)
    {
        var header = Encoding.ASCII.GetBytes($"blob {content.Length}\0");
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        sha.AppendData(header);
        sha.AppendData(content);
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    // The import path throws a mix of exception types for broken input: report them uniformly.
    private static T Parse<T>(Func<T> import)
    {
        try
        {
            return import();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new InvalidOperationException("The file is not a valid item: " + exception.Message, exception);
        }
    }

    private static string StripBom(string text) => text.Length > 0 && text[0] == '\uFEFF' ? text.Substring(1) : text;
}
