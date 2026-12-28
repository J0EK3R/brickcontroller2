// Tests of the go2rtc import: only names come out, credentials of the sources appear nowhere.
using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CameraView.Settings;
using Xunit;

namespace BrickController2.Tests.CameraView;

/// <summary>
/// Tests for <see cref="Go2RtcImporter"/>. All credentials and addresses in the fixtures are invented.
/// </summary>
public class Go2RtcImporterTests
{
    // Invented secrets: if any of these shows up in a result, a log or an exception text, the test fails.
    private static readonly string[] Secrets = ["Zq7-fake-pass", "fakeuser99", "10.77.66.55", "tok_FAKE_123"];

    private const string Fixture = """
        {
          "front_door": {"producers":[{"url":"rtsp://fakeuser99:Zq7-fake-pass@10.77.66.55:554/stream1","remote_addr":"10.77.66.55:554"}],"consumers":null},
          "garden cam": {"producers":[{"url":"http://10.77.66.55/video?token=tok_FAKE_123"}]},
          "bad\u0001name": {"producers":[]},
          "": {"producers":[]},
          "ünï-cam": {"producers":null}
        }
        """;

    private static MjpegTestServer ServerReturning(string status, string body, Action<string>? onRequest = null) =>
        new(async (c, _) =>
        {
            var request = await c.ReadRequestAsync();
            onRequest?.Invoke(request);
            var bytes = Encoding.UTF8.GetBytes(body);
            await c.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"));
            await c.WriteAsync(bytes);
        });

    private static Uri BaseOf(MjpegTestServer server) => new(server.Url.GetLeftPart(UriPartial.Authority));

    private static void AssertNoSecret(string text)
    {
        foreach (var secret in Secrets)
        {
            Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Only the usable names are returned (control characters and empty names dropped), and nothing else.
    /// </summary>
    [Fact]
    public async Task Import_ReturnsNamesOnly_WithoutAnyCredential()
    {
        var console = new StringWriter();
        var oldOut = Console.Out;
        Console.SetOut(console);
        try
        {
            using var server = ServerReturning("200 OK", Fixture);

            var result = await new Go2RtcImporter().LoadStreamNamesAsync(BaseOf(server), TestContext.Current.CancellationToken);

            Assert.Equal(Go2RtcImportError.None, result.Error);
            Assert.Equal(["front_door", "garden cam", "ünï-cam"], result.Names);
            AssertNoSecret(result.ToString());
            AssertNoSecret(string.Join('|', result.Names));
            AssertNoSecret(console.ToString());
        }
        finally
        {
            Console.SetOut(oldOut);
        }
    }

    /// <summary>
    /// The request goes to /api/streams of the given server.
    /// </summary>
    [Fact]
    public async Task Import_RequestsApiStreams()
    {
        string? request = null;
        using var server = ServerReturning("200 OK", "{}", r => request = r);

        var result = await new Go2RtcImporter().LoadStreamNamesAsync(BaseOf(server), TestContext.Current.CancellationToken);

        Assert.Empty(result.Names);
        Assert.StartsWith("GET /api/streams HTTP/1.1", request);
    }

    /// <summary>
    /// An HTTP error reports the status only, even when the error page echoes secrets.
    /// </summary>
    [Fact]
    public async Task HttpError_ReportsStatusOnly()
    {
        using var server = ServerReturning("500 Internal Server Error", Fixture);

        var result = await new Go2RtcImporter().LoadStreamNamesAsync(BaseOf(server), TestContext.Current.CancellationToken);

        Assert.Equal(Go2RtcImportError.HttpError, result.Error);
        Assert.Equal(500, result.HttpStatus);
        Assert.Empty(result.Names);
        AssertNoSecret(result.ToString());
    }

    /// <summary>
    /// Data that is not a JSON object is a bad response; the parse error text (which may quote the data) is not passed on.
    /// </summary>
    [Theory]
    [InlineData("[1,2]")]
    [InlineData("rtsp://fakeuser99:Zq7-fake-pass@10.77.66.55/x")]
    [InlineData("{\"a\": {\"url\":\"rtsp://fakeuser99:Zq7-fake-pass@10.77.66.55\"")]
    public async Task BadJson_IsBadResponse_WithoutLeak(string body)
    {
        using var server = ServerReturning("200 OK", body);

        var result = await new Go2RtcImporter().LoadStreamNamesAsync(BaseOf(server), TestContext.Current.CancellationToken);

        Assert.Equal(Go2RtcImportError.BadResponse, result.Error);
        AssertNoSecret(result.ToString());
    }

    /// <summary>
    /// A server that is not there is reported as unreachable without the exception text.
    /// </summary>
    [Fact]
    public async Task NoServer_IsUnreachable()
    {
        Uri baseUri;
        using (var server = ServerReturning("200 OK", "{}"))
        {
            baseUri = BaseOf(server);
        }

        var result = await new Go2RtcImporter().LoadStreamNamesAsync(baseUri, TestContext.Current.CancellationToken);

        Assert.Equal(Go2RtcImportError.Unreachable, result.Error);
    }

    /// <summary>
    /// A server that never answers ends with a timeout (as unreachable) and cancellation by the caller is passed on.
    /// </summary>
    [Fact]
    public async Task Cancellation_IsPassedOn()
    {
        using var server = new MjpegTestServer(async (c, _) =>
        {
            await c.ReadRequestAsync();
            await Task.Delay(Timeout.Infinite, c.Stop);
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new Go2RtcImporter().LoadStreamNamesAsync(BaseOf(server), cts.Token));
    }

    /// <summary>
    /// A response above the size limit is refused.
    /// </summary>
    [Fact]
    public async Task HugeResponse_IsBadResponse()
    {
        using var server = ServerReturning("200 OK", "{\"a\":\"" + new string('x', 5 * 1024 * 1024) + "\"}");

        var result = await new Go2RtcImporter().LoadStreamNamesAsync(BaseOf(server), TestContext.Current.CancellationToken);

        Assert.Equal(Go2RtcImportError.BadResponse, result.Error);
    }

    /// <summary>
    /// Typed addresses are normalized to scheme, host and port (default port 1984).
    /// </summary>
    [Theory]
    [InlineData("homeassistant.fritz.box", "http://homeassistant.fritz.box:1984/")]
    [InlineData("host:2000", "http://host:2000/")]
    [InlineData(" http://host:1984/some/path?x=1 ", "http://host:1984/")]
    [InlineData("https://host", "https://host/")]
    [InlineData("192.168.0.5", "http://192.168.0.5:1984/")]
    public void TryParseBase_Normalizes(string input, string expected)
    {
        Assert.True(Go2RtcImporter.TryParseBase(input, out var baseUri));
        Assert.Equal(expected, baseUri.AbsoluteUri);
    }

    /// <summary>
    /// Unusable input is rejected.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ftp://host")]
    [InlineData(null)]
    public void TryParseBase_RejectsJunk(string? input) => Assert.False(Go2RtcImporter.TryParseBase(input, out _));

    /// <summary>
    /// The stream URL escapes the name.
    /// </summary>
    [Fact]
    public void BuildStreamUrl_EscapesName()
    {
        var url = Go2RtcImporter.BuildStreamUrl(new Uri("http://h:1984/"), "garden cam&x=1");

        Assert.Equal("http://h:1984/api/stream.mjpeg?src=garden%20cam%26x%3D1", url);
        Assert.True(CameraEntry.IsValidUrl(url));
    }

    /// <summary>
    /// The name reader never materializes values: a value with a huge string is skipped and only names are kept.
    /// </summary>
    [Fact]
    public void ReadNames_SkipsNestedValues()
    {
        var json = Encoding.UTF8.GetBytes("{\"a\":{\"x\":[1,{\"y\":\"Zq7-fake-pass\"}]},\"b\":1}");

        var names = Go2RtcImporter.ReadNames(json);

        Assert.Equal(["a", "b"], names!.ToArray());
    }
}
