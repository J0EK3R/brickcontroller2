// StickFirmwareCatalog: where firmware images come from (bundled in the package, newest GitHub release) and which version is newer.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BrickController2.Linux.UsbStick;

/// <summary>
/// Where an image comes from.
/// </summary>
public enum StickImageOrigin
{
    /// <summary>
    /// Shipped in the package of the host (works offline).
    /// </summary>
    Bundled,

    /// <summary>
    /// Asset of the newest GitHub release.
    /// </summary>
    Release,

    /// <summary>
    /// A file the user gave (path, upload or base64).
    /// </summary>
    File,
}

/// <summary>
/// The merged image shipped in the package, described by its <c>manifest.json</c>.
/// </summary>
/// <param name="Version">Firmware version text, for example <c>0.4.0</c>.</param>
/// <param name="Protocol">Protocol version as major.minor.</param>
/// <param name="Sha256">SHA-256 of the image file as lower case hex.</param>
/// <param name="Path">Full path of the image file.</param>
/// <param name="SourceCommit">Commit of the firmware sources the image was built from.</param>
/// <param name="FlashSize">Flash size the image header declares (for example <c>8MB</c>).</param>
public sealed record BundledStickImage(string Version, string Protocol, string Sha256, string Path, string? SourceCommit, string? FlashSize)
{
    /// <summary>
    /// The version as a comparable value, null when the manifest text is not a plain version.
    /// </summary>
    public Version? ParsedVersion => StickVersions.TryParse(Version);
}

/// <summary>
/// The image asset of a GitHub release.
/// </summary>
/// <param name="Tag">Tag of the release, for example <c>v0.1.0</c>.</param>
/// <param name="AssetName">File name of the asset.</param>
/// <param name="AssetUrl">Download address.</param>
/// <param name="Sha256">SHA-256 from the digest of the asset or its sidecar file; null when the release gives none (then it is not installable).</param>
public sealed record StickReleaseImage(string Tag, string AssetName, string AssetUrl, string? Sha256)
{
    /// <summary>
    /// The version of the tag, null when the tag is not a plain version.
    /// </summary>
    public Version? ParsedVersion => StickVersions.TryParse(Tag);

    /// <summary>
    /// True when a checksum is known, so the image can be verified before it is written.
    /// </summary>
    public bool Installable => Sha256 is not null;
}

/// <summary>
/// Outcome of "check for updates".
/// </summary>
/// <param name="Code">ok, no_checksum, no_asset, no_release, offline, rate_limited or failed.</param>
/// <param name="Message">A readable sentence.</param>
/// <param name="Image">The release image when one was found (also when it has no checksum).</param>
/// <param name="CheckedAt">When the check ran.</param>
public sealed record StickReleaseCheck(string Code, string Message, StickReleaseImage? Image, DateTimeOffset CheckedAt)
{
    /// <summary>
    /// True when a release with a usable checksum was found.
    /// </summary>
    public bool HasInstallableImage => Image?.Installable == true;
}

/// <summary>
/// Knows the bundled image and the newest release and answers "is there a newer version than the one on the stick". The release is
/// asked only when someone clicks "Check for updates" (or the MCP tool is told to); nothing polls in the background and being offline
/// is a message, never an error state.
/// </summary>
public sealed class StickFirmwareCatalog
{
    /// <summary>
    /// Repository of the stick firmware.
    /// </summary>
    public const string ReleaseRepository = "J0EK3R/ble-usb-advertiser";

    /// <summary>
    /// Environment variable that overrides the folder with the bundled image.
    /// </summary>
    public const string DirectoryVariable = "BC2_STICK_FIRMWARE_DIR";

    private const int MaxRedirects = 5;

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private readonly Func<string> _directory;
    private readonly Func<HttpMessageHandler> _handlerFactory;
    private readonly TimeProvider _clock;
    private readonly object _lock = new();
    private StickReleaseCheck? _lastCheck;

    /// <summary>
    /// Creates the catalog.
    /// </summary>
    /// <param name="directory">Folder of the bundled image; null = <see cref="DefaultDirectory"/>.</param>
    /// <param name="handlerFactory">Creates the HTTP handler for the release check (tests pass a canned one); null = the default handler.</param>
    /// <param name="clock">Clock for the time of the check.</param>
    public StickFirmwareCatalog(Func<string>? directory = null, Func<HttpMessageHandler>? handlerFactory = null, TimeProvider? clock = null)
    {
        _directory = directory ?? DefaultDirectory;
        // no automatic redirects: GetImageBytesAsync follows them itself and checks every hop
        _handlerFactory = handlerFactory ?? (() => new SocketsHttpHandler { AllowAutoRedirect = false });
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// <c>firmware/stick</c> next to the program, or the folder named by <see cref="DirectoryVariable"/>.
    /// </summary>
    public static string DefaultDirectory()
    {
        var configured = Environment.GetEnvironmentVariable(DirectoryVariable);
        return string.IsNullOrWhiteSpace(configured) ? Path.Combine(AppContext.BaseDirectory, "firmware", "stick") : configured;
    }

    /// <summary>
    /// The result of the last release check, null before the first one.
    /// </summary>
    public StickReleaseCheck? LastCheck
    {
        get
        {
            lock (_lock)
            {
                return _lastCheck;
            }
        }
    }

    /// <summary>
    /// Reads the manifest of the bundled image.
    /// </summary>
    /// <param name="problem">Why there is no bundled image (null when there is one).</param>
    /// <returns>The image, or null when the folder or the manifest is missing or unreadable.</returns>
    public BundledStickImage? ReadBundled(out string? problem)
    {
        var directory = _directory();
        var manifest = Path.Combine(directory, "manifest.json");
        if (!File.Exists(manifest))
        {
            problem = $"No bundled firmware image ({manifest} is missing).";
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(manifest));
            var root = document.RootElement;
            var file = root.GetProperty("file").GetString();
            var chip = root.TryGetProperty("chip", out var chipElement) ? chipElement.GetString() : "esp32s3";
            if (string.IsNullOrWhiteSpace(file) || file.Contains('/') || file.Contains('\\') || file.Contains(".."))
            {
                problem = "The manifest of the bundled firmware names no valid file.";
                return null;
            }

            if (!string.Equals(chip, "esp32s3", StringComparison.OrdinalIgnoreCase))
            {
                problem = $"The bundled firmware is for {chip}, not for the ESP32-S3.";
                return null;
            }

            problem = null;
            return new BundledStickImage(
                root.GetProperty("version").GetString() ?? string.Empty,
                root.TryGetProperty("protocol", out var protocol) ? protocol.GetString() ?? string.Empty : string.Empty,
                (root.GetProperty("sha256").GetString() ?? string.Empty).ToLowerInvariant(),
                Path.Combine(directory, file),
                root.TryGetProperty("sourceCommit", out var commit) ? commit.GetString() : null,
                root.TryGetProperty("flashSize", out var flash) ? flash.GetString() : null);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or IOException)
        {
            problem = "The manifest of the bundled firmware cannot be read: " + ex.Message;
            return null;
        }
    }

    /// <summary>
    /// Reads the bundled image file and checks it against the SHA-256 of the manifest.
    /// </summary>
    /// <exception cref="StickToolException">no_bundled_image or sha_mismatch.</exception>
    public async Task<(BundledStickImage Image, byte[] Content)> LoadBundledAsync()
    {
        var image = ReadBundled(out var problem) ?? throw new StickToolException("no_bundled_image", problem ?? "No bundled firmware image.");
        if (!File.Exists(image.Path))
        {
            throw new StickToolException("no_bundled_image", $"The bundled firmware file {image.Path} is missing.");
        }

        var content = await File.ReadAllBytesAsync(image.Path).ConfigureAwait(false);
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(content)), image.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new StickToolException("sha_mismatch", "The bundled firmware does not match its manifest (damaged package).");
        }

        return (image, content);
    }

    /// <summary>
    /// Asks GitHub for the newest release (10 s per try, one retry) and remembers the answer.
    /// </summary>
    /// <param name="cancellationToken">Cancels the check.</param>
    public async Task<StickReleaseCheck> CheckReleaseAsync(CancellationToken cancellationToken = default)
    {
        var result = await CheckCoreAsync(cancellationToken).ConfigureAwait(false);
        lock (_lock)
        {
            _lastCheck = result;
        }

        return result;
    }

    /// <summary>
    /// Downloads the asset of a release image and checks its SHA-256.
    /// </summary>
    /// <param name="image">The release image (must have a checksum).</param>
    /// <param name="cancellationToken">Cancels the download.</param>
    /// <exception cref="StickToolException">no_checksum, download_failed, invalid_image or sha_mismatch.</exception>
    public async Task<byte[]> DownloadAsync(StickReleaseImage image, CancellationToken cancellationToken = default)
    {
        if (image.Sha256 is null)
        {
            throw new StickToolException("no_checksum", "The release gives no checksum for its image; it is not installed.");
        }

        var content = await GetImageBytesAsync(image.AssetUrl, "release image", cancellationToken).ConfigureAwait(false);

        if (!string.Equals(Convert.ToHexString(SHA256.HashData(content)), image.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new StickToolException("sha_mismatch", "The SHA-256 of the downloaded image does not match the release.");
        }

        return content;
    }

    /// <summary>
    /// Downloads an image from an address the caller named (https only, at most 8 MB, also across redirects).
    /// </summary>
    /// <param name="url">An https address.</param>
    /// <param name="cancellationToken">Cancels the download.</param>
    /// <exception cref="StickToolException">invalid_argument (not https), invalid_image (too large) or download_failed.</exception>
    public Task<byte[]> DownloadUrlAsync(string url, CancellationToken cancellationToken = default)
        => GetImageBytesAsync(url, "image", cancellationToken);

    /// <summary>
    /// The highest plain version among the bundled image and the image of the last release check (only an installable release counts).
    /// </summary>
    /// <param name="source">Where the highest version is offered.</param>
    /// <returns>The version, or null when none is known.</returns>
    public Version? NewestVersion(out StickImageOrigin source)
    {
        var bundled = ReadBundled(out _)?.ParsedVersion;
        var release = LastCheck is { HasInstallableImage: true } check ? check.Image!.ParsedVersion : null;
        if (release is not null && (bundled is null || release > bundled))
        {
            source = StickImageOrigin.Release;
            return release;
        }

        source = StickImageOrigin.Bundled;
        return bundled;
    }

    /// <summary>
    /// The update rule: an update is offered only when the stick runs a plain version and a newer one is available. A stick with an
    /// unknown version or a newer one never gets an "update" (a downgrade needs an explicit image choice).
    /// </summary>
    /// <param name="installed">Firmware text the stick reported, for example <c>0.3.0</c>.</param>
    /// <param name="newest">The highest available version, from <see cref="NewestVersion"/>.</param>
    public static bool IsUpdate(string? installed, Version? newest)
    {
        var current = StickVersions.TryParse(installed);
        return current is not null && newest is not null && newest > current;
    }

    /// <summary>
    /// The HTTP part of <see cref="CheckReleaseAsync"/>, one retry included.
    /// </summary>
    private async Task<StickReleaseCheck> CheckCoreAsync(CancellationToken cancellationToken)
    {
        StickReleaseCheck? last = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            last = await TryCheckOnceAsync(cancellationToken).ConfigureAwait(false);
            if (last.Code is not ("offline" or "failed"))
            {
                return last;
            }
        }

        return last!;
    }

    private async Task<StickReleaseCheck> TryCheckOnceAsync(CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        try
        {
            using var client = NewClient(RequestTimeout);
            using var response = await client.GetAsync($"https://api.github.com/repos/{ReleaseRepository}/releases/latest", cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new StickReleaseCheck("no_release", "The repository has no release yet.", null, now);
            }

            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                return new StickReleaseCheck("rate_limited", "GitHub refused the request (rate limit); try again later.", null, now);
            }

            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return await ReadReleaseAsync(json, now, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (StickToolException ex)
        {
            // the checksum file could not be read safely (not https, too large, download failed)
            return new StickReleaseCheck("failed", "The checksum of the release could not be read: " + ex.Message, null, now);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new StickReleaseCheck("offline", "GitHub cannot be reached: " + ex.Message, null, now);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return new StickReleaseCheck("failed", "The answer of GitHub could not be read: " + ex.Message, null, now);
        }
    }

    /// <summary>
    /// Picks the merged image asset and its checksum (the <c>digest</c> field, else a <c>.sha256</c> sidecar asset).
    /// </summary>
    private async Task<StickReleaseCheck> ReadReleaseAsync(string json, DateTimeOffset now, CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var tag = root.GetProperty("tag_name").GetString() ?? string.Empty;
        var assets = root.TryGetProperty("assets", out var list) ? list.EnumerateArray().ToList() : [];
        var image = assets.FirstOrDefault(a => IsImageAsset(a.GetProperty("name").GetString()));
        if (image.ValueKind != JsonValueKind.Object)
        {
            return new StickReleaseCheck("no_asset", $"Release {tag} has no merged firmware image (bc2-usb-advertiser-*-merged.bin).", null, now);
        }

        var name = image.GetProperty("name").GetString()!;
        var url = image.GetProperty("browser_download_url").GetString()!;
        var sha = ReadDigest(image);
        if (sha is null)
        {
            var sidecar = assets.FirstOrDefault(a => a.GetProperty("name").GetString() == name + ".sha256");
            if (sidecar.ValueKind == JsonValueKind.Object)
            {
                var text = await GetImageBytesAsync(sidecar.GetProperty("browser_download_url").GetString()!, "checksum file", cancellationToken).ConfigureAwait(false);
                sha = ParseSidecar(System.Text.Encoding.UTF8.GetString(text));
            }
        }

        var release = new StickReleaseImage(tag, name, url, sha);
        return sha is null
            ? new StickReleaseCheck("no_checksum", $"Release {tag} has an image but no checksum; it cannot be verified and is not offered for installation.", release, now)
            : new StickReleaseCheck("ok", $"Newest release: {tag}.", release, now);
    }

    private static bool IsImageAsset(string? name) =>
        name is not null && name.StartsWith("bc2-usb-advertiser-", StringComparison.Ordinal) && name.EndsWith("-merged.bin", StringComparison.Ordinal);

    /// <summary>
    /// The <c>digest</c> field of an asset (<c>sha256:hex</c>).
    /// </summary>
    private static string? ReadDigest(JsonElement asset)
    {
        var digest = asset.TryGetProperty("digest", out var element) && element.ValueKind == JsonValueKind.String ? element.GetString() : null;
        return digest is not null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? ValidHex(digest[7..]) : null;
    }

    /// <summary>
    /// A <c>sha256sum</c> style file: the first word is the checksum.
    /// </summary>
    private static string? ParseSidecar(string text) => ValidHex(text.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault());

    private static string? ValidHex(string? text) =>
        text is { Length: 64 } && text.All(Uri.IsHexDigit) ? text.ToLowerInvariant() : null;

    private HttpClient NewClient(TimeSpan timeout)
    {
        var client = new HttpClient(_handlerFactory(), disposeHandler: true) { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("BrickController2-Linux");
        return client;
    }

    /// <summary>
    /// Reads an image over https: redirects are followed by hand (at most 5) and every hop must be https again, and the body is
    /// counted while it is read, so a server that lies about (or omits) Content-Length cannot make the host buffer more than 8 MB.
    /// </summary>
    private async Task<byte[]> GetImageBytesAsync(string url, string what, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new StickToolException("invalid_argument", $"The {what} address must be an https address.");
        }

        try
        {
            using var client = NewClient(TimeSpan.FromSeconds(60));
            for (var hop = 0; hop <= MaxRedirects; hop++)
            {
                using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
                    or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                {
                    var next = response.Headers.Location is { } location ? new Uri(uri, location) : null;
                    if (next is null || next.Scheme != Uri.UriSchemeHttps)
                    {
                        throw new StickToolException("invalid_argument", $"The {what} download was redirected to an address that is not https.");
                    }

                    uri = next;
                    continue;
                }

                response.EnsureSuccessStatusCode();
                return await ReadLimitedAsync(response.Content, what, cancellationToken).ConfigureAwait(false);
            }

            throw new StickToolException("download_failed", $"The {what} download was redirected too often.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new StickToolException("download_failed", $"The {what} could not be downloaded: {ex.Message}");
        }
    }

    /// <summary>
    /// Copies the body into memory and stops with invalid_image as soon as it exceeds the limit.
    /// </summary>
    private static async Task<byte[]> ReadLimitedAsync(HttpContent content, string what, CancellationToken cancellationToken)
    {
        var tooLarge = new StickToolException("invalid_image", $"The {what} is larger than {StickImageValidator.MaxBytes / 1024 / 1024} MB.");
        if (content.Headers.ContentLength > StickImageValidator.MaxBytes)
        {
            throw tooLarge;
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > StickImageValidator.MaxBytes)
            {
                throw tooLarge;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}
