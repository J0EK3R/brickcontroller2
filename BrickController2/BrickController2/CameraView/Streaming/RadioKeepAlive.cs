// Keeps a phone's Wi-Fi radio awake while a camera stream runs by sending a tiny packet a few times per second.
using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace BrickController2.CameraView.Streaming;

/// <summary>
/// Sends one byte to the stream host (UDP discard port) every <see cref="Interval"/>.
/// Measured on the test phone (Galaxy S7, Android 8): a stream whose frames arrive in bursts with idle gaps in between
/// makes the Wi-Fi link stall for seconds (even ping packets wait that long), while the same stream is smooth as soon as
/// the phone itself sends something a few times per second; a Wi-Fi high-performance lock did not help.
/// The packet is useless to the host and any error is ignored.
/// </summary>
public sealed class RadioKeepAlive
{
    /// <summary>
    /// Port of the UDP discard service; nothing needs to listen there.
    /// </summary>
    public const int DiscardPort = 9;

    /// <summary>
    /// Time between two packets.
    /// </summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Sends packets to the host until the token is cancelled.
    /// </summary>
    /// <param name="host">Host name or address of the stream source.</param>
    /// <param name="cancellationToken">Stops the loop.</param>
    /// <param name="port">Target port; the discard port unless a test listens elsewhere.</param>
    /// <param name="interval">Time between two packets; <see cref="Interval"/> unless a test wants it faster.</param>
    public static async Task RunAsync(string host, CancellationToken cancellationToken, int port = DiscardPort, TimeSpan? interval = null)
    {
        using var udp = new UdpClient();
        var payload = new byte[1];
        // The host is resolved once and again only after a failure: a lookup per packet would be five per second.
        IPEndPoint? target = null;
        using var timer = new PeriodicTimer(interval ?? Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    target ??= await ResolveAsync(host, port, cancellationToken).ConfigureAwait(false);
                    await udp.SendAsync(payload, payload.Length, target).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                {
                    // network not available right now: the stream session handles that, the next tick resolves and tries again
                    target = null;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // stopped
        }
    }

    /// <summary>
    /// Resolves the host to its first IPv4 address (the packets are sent from an IPv4 socket).
    /// </summary>
    private static async Task<IPEndPoint> ResolveAsync(string host, int port, CancellationToken cancellationToken)
    {
        var addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        var address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
            ?? throw new SocketException((int)SocketError.HostNotFound);
        return new IPEndPoint(address, port);
    }
}
