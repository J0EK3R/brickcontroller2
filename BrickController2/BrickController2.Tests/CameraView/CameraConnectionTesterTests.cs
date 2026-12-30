// Tests of the camera connection test used by the camera list page.
using System;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CameraView.Settings;
using Xunit;

namespace BrickController2.Tests.CameraView;

/// <summary>
/// Tests for <see cref="CameraConnectionTester"/>.
/// </summary>
public class CameraConnectionTesterTests
{
    /// <summary>
    /// A server that sends pictures gives a successful result with a frame count.
    /// </summary>
    [Fact]
    public async Task Pictures_AreCounted()
    {
        var frame = MjpegFrameParserTests.FakeJpeg(300);
        using var server = new MjpegTestServer(async (c, _) =>
        {
            await c.ReadRequestAsync();
            await c.WriteHeadersAsync();
            while (true)
            {
                await c.WriteFrameAsync(frame);
                await Task.Delay(20, c.Stop);
            }
        });

        var result = await new CameraConnectionTester().TestAsync(server.Url, TimeSpan.FromMilliseconds(600), TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.True(result.Frames >= 3);
    }

    /// <summary>
    /// An address without a server fails with the kind of error, not with the address.
    /// </summary>
    [Fact]
    public async Task NoServer_FailsWithErrorKind()
    {
        Uri url;
        using (var server = new MjpegTestServer((_, _) => Task.CompletedTask))
        {
            url = server.Url;
        }

        var result = await new CameraConnectionTester().TestAsync(url, TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.NotEmpty(result.Error);
        Assert.DoesNotContain("127.0.0.1", result.Error, StringComparison.Ordinal);
    }

    /// <summary>
    /// A server that answers with an HTML page instead of a picture stream is reported as failure.
    /// </summary>
    [Fact]
    public async Task WrongContentType_Fails()
    {
        using var server = new MjpegTestServer(async (c, _) =>
        {
            await c.ReadRequestAsync();
            await c.WriteHeadersAsync("text/html");
            await Task.Delay(Timeout.Infinite, c.Stop);
        });

        var result = await new CameraConnectionTester().TestAsync(server.Url, TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
    }
}
