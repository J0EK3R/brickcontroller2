// Tests of the firmware catalog: bundled manifest, release check with canned GitHub answers, update rule.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.Linux.UsbStick;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Tests.UsbStick;

public sealed class StickFirmwareCatalogTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("bc2-catalog").FullName;
    private readonly byte[] _image = StickImageValidatorTests.Image();

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Sha(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private void WriteBundled(string version = "0.4.0", string? sha = null, string chip = "esp32s3", string file = "fw.bin")
    {
        File.WriteAllBytes(Path.Combine(_folder, "fw.bin"), _image);
        File.WriteAllText(Path.Combine(_folder, "manifest.json"),
            $$"""{"version":"{{version}}","protocol":"1.3","chip":"{{chip}}","flashSize":"8MB","sha256":"{{sha ?? Sha(_image)}}","file":"{{file}}","sourceCommit":"4342d39"}""");
    }

    private StickFirmwareCatalog Catalog(Func<HttpRequestMessage, HttpResponseMessage>? http = null) =>
        new(() => _folder, http is null ? null : () => new Canned(http));

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static string Release(string tag, string assets) => $$"""{"tag_name":"{{tag}}","assets":[{{assets}}]}""";

    private static string Asset(string name, string? digest = null) =>
        $$"""{"name":"{{name}}","browser_download_url":"https://example.invalid/{{name}}"{{(digest is null ? "" : $",\"digest\":\"{digest}\"")}}}""";

    [Fact]
    public async Task BundledImageIsReadAndVerified()
    {
        WriteBundled();

        var (image, content) = await Catalog().LoadBundledAsync();

        image.Version.Should().Be("0.4.0");
        image.Protocol.Should().Be("1.3");
        image.SourceCommit.Should().Be("4342d39");
        image.ParsedVersion.Should().Be(new Version(0, 4, 0));
        content.Should().Equal(_image);
    }

    [Fact]
    public async Task DamagedBundledImageIsRefused()
    {
        WriteBundled(sha: new string('a', 64));

        var act = () => Catalog().LoadBundledAsync();

        (await act.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("sha_mismatch");
    }

    [Theory]
    [InlineData("chip", "esp32c3")]
    [InlineData("file", "../evil.bin")]
    public async Task ManifestWithAWrongChipOrAPathIsRefused(string what, string value)
    {
        WriteBundled(chip: what == "chip" ? value : "esp32s3", file: what == "file" ? value : "fw.bin");

        var act = () => Catalog().LoadBundledAsync();

        (await act.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("no_bundled_image");
    }

    [Fact]
    public void MissingManifestIsAMessageNotAnError()
    {
        Catalog().ReadBundled(out var problem).Should().BeNull();

        problem.Should().Contain("manifest.json");
    }

    [Fact]
    public async Task ReleaseWithDigestIsInstallableAndDownloadIsVerified()
    {
        var release = _image;
        var catalog = Catalog(request => request.RequestUri!.AbsolutePath.StartsWith("/repos/")
            ? Json(Release("v0.5.0", Asset("bc2-usb-advertiser-0.5.0-merged.bin", "sha256:" + Sha(release).ToUpperInvariant())))
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(release) });

        var check = await catalog.CheckReleaseAsync();

        check.Code.Should().Be("ok");
        check.HasInstallableImage.Should().BeTrue();
        check.Image!.ParsedVersion.Should().Be(new Version(0, 5, 0));
        (await catalog.DownloadAsync(check.Image)).Should().Equal(release);
        catalog.LastCheck.Should().Be(check);
    }

    [Fact]
    public async Task DownloadThatDoesNotMatchTheDigestIsRefused()
    {
        var catalog = Catalog(request => request.RequestUri!.AbsolutePath.StartsWith("/repos/")
            ? Json(Release("v0.5.0", Asset("bc2-usb-advertiser-0.5.0-merged.bin", "sha256:" + new string('b', 64))))
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_image) });
        var check = await catalog.CheckReleaseAsync();

        var act = () => catalog.DownloadAsync(check.Image!);

        (await act.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("sha_mismatch");
    }

    [Fact]
    public async Task SidecarFileSuppliesTheChecksumWhenThereIsNoDigest()
    {
        var name = "bc2-usb-advertiser-0.5.0-merged.bin";
        var catalog = Catalog(request => request.RequestUri!.AbsolutePath.StartsWith("/repos/")
            ? Json(Release("v0.5.0", Asset(name) + "," + Asset(name + ".sha256")))
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{Sha(_image)}  {name}\n") });

        var check = await catalog.CheckReleaseAsync();

        check.Code.Should().Be("ok");
        check.Image!.Sha256.Should().Be(Sha(_image));
    }

    [Fact]
    public async Task ReleaseWithoutAnyChecksumIsShownButNotInstallable()
    {
        var catalog = Catalog(_ => Json(Release("v0.1.0", Asset("bc2-usb-advertiser-0.1.0-merged.bin"))));

        var check = await catalog.CheckReleaseAsync();

        check.Code.Should().Be("no_checksum");
        check.Image.Should().NotBeNull();
        check.HasInstallableImage.Should().BeFalse();
        var act = () => catalog.DownloadAsync(check.Image!);
        (await act.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("no_checksum");
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "no_release")]
    [InlineData(HttpStatusCode.Forbidden, "rate_limited")]
    [InlineData(HttpStatusCode.TooManyRequests, "rate_limited")]
    public async Task HttpAnswersBecomeReadableResults(HttpStatusCode status, string code)
    {
        var check = await Catalog(_ => new HttpResponseMessage(status)).CheckReleaseAsync();

        check.Code.Should().Be(code);
        check.Message.Should().NotBeNullOrWhiteSpace();
        check.Image.Should().BeNull();
    }

    [Fact]
    public async Task ReleaseWithoutAMergedImageIsNoAsset()
    {
        var check = await Catalog(_ => Json(Release("v0.1.0", Asset("source.zip")))).CheckReleaseAsync();

        check.Code.Should().Be("no_asset");
    }

    [Fact]
    public async Task OfflineIsTriedTwiceAndThenAMessage()
    {
        var calls = 0;
        var check = await Catalog(_ => { calls++; throw new HttpRequestException("no route"); }).CheckReleaseAsync();

        check.Code.Should().Be("offline");
        calls.Should().Be(2);
        check.Message.Should().Contain("no route");
    }

    [Fact]
    public async Task UnreadableAnswerIsFailedNotAnException()
    {
        (await Catalog(_ => Json("{not json")).CheckReleaseAsync()).Code.Should().Be("failed");
    }

    [Fact]
    public async Task OldReleaseDoesNotBeatTheBundledVersion()
    {
        WriteBundled("0.4.0");
        var catalog = Catalog(_ => Json(Release("v0.1.0", Asset("bc2-usb-advertiser-0.1.0-merged.bin", "sha256:" + Sha(_image)))));
        await catalog.CheckReleaseAsync();

        catalog.NewestVersion(out var source).Should().Be(new Version(0, 4, 0));

        source.Should().Be(StickImageOrigin.Bundled);
    }

    [Fact]
    public async Task NewerInstallableReleaseWins()
    {
        WriteBundled("0.4.0");
        var catalog = Catalog(_ => Json(Release("v0.5.0", Asset("bc2-usb-advertiser-0.5.0-merged.bin", "sha256:" + Sha(_image)))));
        await catalog.CheckReleaseAsync();

        catalog.NewestVersion(out var source).Should().Be(new Version(0, 5, 0));

        source.Should().Be(StickImageOrigin.Release);
    }

    [Fact]
    public async Task NewerReleaseWithoutChecksumIsNotOffered()
    {
        WriteBundled("0.4.0");
        var catalog = Catalog(_ => Json(Release("v0.9.0", Asset("bc2-usb-advertiser-0.9.0-merged.bin"))));
        await catalog.CheckReleaseAsync();

        catalog.NewestVersion(out _).Should().Be(new Version(0, 4, 0));
    }

    [Theory]
    [InlineData("0.3.0", "0.4.0", true)]
    [InlineData("0.4.0", "0.4.0", false)] // same version: reinstall, no update
    [InlineData("0.5.0", "0.4.0", false)] // never a downgrade through "update"
    [InlineData("v0.1.0-21-g4342d39", "0.4.0", false)] // unknown version of a development build
    [InlineData(null, "0.4.0", false)] // a stick without BC2 firmware gets "install", not "update"
    public void UpdateRule(string? installed, string newest, bool expected) =>
        StickFirmwareCatalog.IsUpdate(installed, StickVersions.TryParse(newest)).Should().Be(expected);

    [Fact]
    public void NoVersionAvailableMeansNoUpdate() => StickFirmwareCatalog.IsUpdate("0.3.0", null).Should().BeFalse();

    private static string ThisFile([System.Runtime.CompilerServices.CallerFilePath] string file = "") => file;

    [Fact]
    public async Task TheImageShippedInTheRepositoryIsAValidBc2Image()
    {
        // linux/tests/BrickController2.Linux.Tests/UsbStick/<this file> -> linux/firmware/stick
        var shipped = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", "..", "..", "firmware", "stick"));
        var catalog = new StickFirmwareCatalog(() => shipped);

        var (manifest, content) = await catalog.LoadBundledAsync(); // also checks the file against the SHA-256 of the manifest
        var info = StickImageValidator.Inspect(content, manifest.Sha256);

        info.IsBc2Image.Should().BeTrue();
        info.FlashBytes.Should().Be(8 * 1024 * 1024);
        manifest.ParsedVersion.Should().NotBeNull("the manifest version is a plain x.y.z");
        manifest.SourceCommit.Should().MatchRegex("^[0-9a-f]{7}$");
        manifest.Protocol.Should().MatchRegex(@"^\d+\.\d+$");
        Path.GetFileName(manifest.Path).Should().Be($"bc2-usb-advertiser-{manifest.Version}-merged.bin");
    }

    [Fact]
    public void DirectoryCanBeOverriddenByTheEnvironment()
    {
        Environment.SetEnvironmentVariable(StickFirmwareCatalog.DirectoryVariable, _folder);
        try
        {
            StickFirmwareCatalog.DefaultDirectory().Should().Be(_folder);
        }
        finally
        {
            Environment.SetEnvironmentVariable(StickFirmwareCatalog.DirectoryVariable, null);
        }
    }

    // ------------------------------------------------------------------ download limits and https

    private static StickReleaseImage ReleaseImage(string sha, string url = "https://example.invalid/fw.bin") => new("v0.5.0", "fw.bin", url, sha);

    [Fact]
    public async Task OversizedBodyWithoutContentLengthIsStoppedWhileReading()
    {
        var read = 0L;
        var catalog = Catalog(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new CountingContent(StickImageValidator.MaxBytes * 3L, n => read = n) });

        var act = () => catalog.DownloadAsync(ReleaseImage(new string('a', 64)));

        (await act.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("invalid_image");
        read.Should().BeLessThan(StickImageValidator.MaxBytes * 2L, "the host never buffers more than the limit plus one chunk");
    }

    [Fact]
    public async Task UrlDownloadStopsAtTheLimitToo()
    {
        var catalog = Catalog(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new CountingContent(StickImageValidator.MaxBytes + 1L, _ => { }) });

        var act = () => catalog.DownloadUrlAsync("https://example.invalid/big.bin");

        (await act.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("invalid_image");
    }

    [Theory]
    [InlineData("http://example.invalid/fw.bin")]
    [InlineData("file:///etc/passwd")]
    [InlineData("not a url")]
    public async Task OnlyHttpsAddressesAreDownloaded(string url)
    {
        var called = false;
        var catalog = Catalog(_ => { called = true; return new HttpResponseMessage(HttpStatusCode.OK); });

        var act = () => catalog.DownloadUrlAsync(url);

        (await act.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("invalid_argument");
        var release = () => catalog.DownloadAsync(ReleaseImage(new string('a', 64), url));
        (await release.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("invalid_argument");
        called.Should().BeFalse();
    }

    [Fact]
    public async Task RedirectToHttpIsRefusedAndRedirectToHttpsIsFollowed()
    {
        var calls = new List<string>();
        var catalog = Catalog(request =>
        {
            calls.Add(request.RequestUri!.ToString());
            return request.RequestUri.AbsolutePath switch
            {
                "/start" => Redirect("https://cdn.example.invalid/real.bin"),
                "/real.bin" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_image) },
                _ => Redirect("http://evil.invalid/fw.bin"),
            };
        });

        (await catalog.DownloadUrlAsync("https://example.invalid/start")).Should().Equal(_image);
        var act = () => catalog.DownloadUrlAsync("https://example.invalid/downgrade");

        (await act.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("invalid_argument");
        calls.Should().NotContain(c => c.StartsWith("http://", StringComparison.Ordinal), "the plain http address is never requested");
    }

    [Fact]
    public async Task EndlessRedirectsAreStopped()
    {
        var catalog = Catalog(_ => Redirect("https://example.invalid/again"));

        var act = () => catalog.DownloadUrlAsync("https://example.invalid/again");

        (await act.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("download_failed");
    }

    private static HttpResponseMessage Redirect(string to)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.Location = new Uri(to);
        return response;
    }

    /// <summary>
    /// A body of a given length that reports no Content-Length and tells how much of it was read.
    /// </summary>
    private sealed class CountingContent(long length, Action<long> report) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => throw new NotSupportedException();

        protected override bool TryComputeLength(out long length1)
        {
            length1 = 0;
            return false;
        }

        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new Counter(length, report));

        private sealed class Counter(long length, Action<long> report) : Stream
        {
            private long _position;
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => _position; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count)
            {
                var n = (int)Math.Min(count, length - _position);
                _position += n;
                report(_position);
                return n;
            }
        }
    }

    /// <summary>
    /// An HTTP handler that answers from a delegate.
    /// </summary>
    private sealed class Canned(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(answer(request));
    }
}
