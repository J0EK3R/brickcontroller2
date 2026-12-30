// Tests of RadioKeepAlive against a local UDP listener.
using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CameraView.Streaming;
using Xunit;

namespace BrickController2.Tests.CameraView;

/// <summary>
/// Tests for <see cref="RadioKeepAlive"/>.
/// </summary>
public class RadioKeepAliveTests
{
    /// <summary>
    /// Packets keep arriving at the target until the token is cancelled, and the loop then ends.
    /// </summary>
    [Fact]
    public async Task SendsPacketsUntilCancelled()
    {
        using var listener = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)listener.Client.LocalEndPoint!).Port;
        using var cts = new CancellationTokenSource();

        var run = RadioKeepAlive.RunAsync("127.0.0.1", cts.Token, port, TimeSpan.FromMilliseconds(20));
        for (var i = 0; i < 3; i++)
        {
            var packet = await listener.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Single(packet.Buffer);
        }

        cts.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(3));
    }

    /// <summary>
    /// A host that cannot be resolved does not break the loop.
    /// </summary>
    [Fact]
    public async Task UnreachableHost_IsIgnored()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));

        await RadioKeepAlive.RunAsync("host.invalid", cts.Token, interval: TimeSpan.FromMilliseconds(20)).WaitAsync(TimeSpan.FromSeconds(3));
    }
}
