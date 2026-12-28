// Tests for the staggered multi-address TCP connect used by the camera streams.
using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CameraView.Streaming;
using Xunit;

namespace BrickController2.Tests.CameraView;

/// <summary>
/// Checks that dead addresses do not delay the connection and that failures are reported.
/// </summary>
public class StaggeredConnectorTests
{
    /// <summary>
    /// An address that does not exist in front of a working one: the working one wins quickly.
    /// </summary>
    [Fact]
    public async Task DeadFirstAddress_StillConnectsToTheSecond()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        // 192.0.2.1 is reserved for documentation: it either fails at once or never answers.
        var addresses = new[] { IPAddress.Parse("192.0.2.1"), IPAddress.Loopback };

        using var socket = await StaggeredConnector.ConnectAsync(addresses, port, _ => { }, CancellationToken.None, TimeSpan.FromMilliseconds(50))
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(socket.Connected);
    }

    /// <summary>
    /// Nothing listens on any address: the call fails with a socket error instead of hanging.
    /// </summary>
    [Fact]
    public async Task NoAddressAnswers_Throws()
    {
        // Reserve a free port, then close it so that connecting is refused.
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        await Assert.ThrowsAsync<SocketException>(() =>
            StaggeredConnector.ConnectAsync(new[] { IPAddress.Loopback }, port, _ => { }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
    }

    /// <summary>
    /// An empty address list is a failed name lookup.
    /// </summary>
    [Fact]
    public async Task NoAddresses_Throws()
    {
        await Assert.ThrowsAsync<SocketException>(() =>
            StaggeredConnector.ConnectAsync(Array.Empty<IPAddress>(), 80, _ => { }, CancellationToken.None));
    }

    /// <summary>
    /// A cancelled token ends the attempts with an OperationCanceledException.
    /// </summary>
    [Fact]
    public async Task Cancelled_Throws()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            StaggeredConnector.ConnectAsync(new[] { IPAddress.Parse("192.0.2.1") }, 80, _ => { }, cts.Token));
    }
}
