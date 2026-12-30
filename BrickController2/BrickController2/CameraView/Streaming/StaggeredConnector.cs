// Opens a TCP connection to a host name that resolves to several addresses without waiting for each dead one in turn.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace BrickController2.CameraView.Streaming;

/// <summary>
/// Connects like "happy eyeballs": the first address is tried at once, every further address starts a short stagger
/// later, the first connection that succeeds wins and the others are abandoned.
/// Measured on the test bench: a router name with a stale second address made every stream start wait for the 3 s
/// connect timeout of the dead address (twice, with the back-off); sequential connecting is the default of
/// <see cref="Socket.ConnectAsync(EndPoint, CancellationToken)"/> for a <see cref="DnsEndPoint"/>.
/// </summary>
public static class StaggeredConnector
{
    /// <summary>
    /// Delay between the start of two address attempts.
    /// </summary>
    public static readonly TimeSpan DefaultStagger = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Resolves the host and connects to the first address that answers.
    /// </summary>
    /// <param name="host">Host name or address literal.</param>
    /// <param name="port">TCP port.</param>
    /// <param name="configure">Applied to every socket before it connects (buffer sizes, no-delay).</param>
    /// <param name="cancellationToken">Cancels all attempts.</param>
    /// <param name="stagger">Delay between attempts; defaults to <see cref="DefaultStagger"/>.</param>
    /// <returns>The connected socket; the caller owns it.</returns>
    public static async Task<Socket> ConnectAsync(string host, int port, Action<Socket> configure, CancellationToken cancellationToken, TimeSpan? stagger = null)
    {
        var addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        return await ConnectAsync(addresses, port, configure, cancellationToken, stagger).ConfigureAwait(false);
    }

    /// <summary>
    /// Connects to the first of the given addresses that answers.
    /// </summary>
    public static async Task<Socket> ConnectAsync(IReadOnlyList<IPAddress> addresses, int port, Action<Socket> configure, CancellationToken cancellationToken, TimeSpan? stagger = null)
    {
        if (addresses.Count == 0)
        {
            throw new SocketException((int)SocketError.HostNotFound);
        }

        var step = stagger ?? DefaultStagger;
        // Cancelled as soon as one attempt wins (or the caller cancels), which abandons the other attempts.
        using var attemptsCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var attempts = addresses.Select((address, index) => TryConnectAsync(address, port, configure, step * index, attemptsCts.Token)).ToList();

        Exception? last = null;
        try
        {
            while (attempts.Count > 0)
            {
                var finished = await Task.WhenAny(attempts).ConfigureAwait(false);
                attempts.Remove(finished);
                try
                {
                    var socket = await finished.ConfigureAwait(false);
                    await attemptsCts.CancelAsync().ConfigureAwait(false);
                    // Sockets of attempts that finished in the same moment must not leak.
                    await DisposeLosersAsync(attempts).ConfigureAwait(false);
                    return socket;
                }
                catch (Exception ex) when (ex is SocketException or OperationCanceledException)
                {
                    last = ex;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            throw last ?? new SocketException((int)SocketError.HostUnreachable);
        }
        finally
        {
            // Whatever ended the call (success, failure, an unexpected exception), no attempt may go on in the background.
            await attemptsCts.CancelAsync().ConfigureAwait(false);
            await DisposeLosersAsync(attempts).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Waits for the attempt's turn, then connects one address.
    /// </summary>
    private static async Task<Socket> TryConnectAsync(IPAddress address, int port, Action<Socket> configure, TimeSpan delay, CancellationToken token)
    {
        if (delay > TimeSpan.Zero)
        {
            await Task.Delay(delay, token).ConfigureAwait(false);
        }

        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            configure(socket);
            await socket.ConnectAsync(new IPEndPoint(address, port), token).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Waits for the remaining attempts (they were cancelled) and disposes the sockets they may still hand out.
    /// </summary>
    private static async Task DisposeLosersAsync(List<Task<Socket>> attempts)
    {
        foreach (var attempt in attempts)
        {
            try
            {
                (await attempt.ConfigureAwait(false)).Dispose();
            }
            catch (Exception)
            {
                // The attempt failed or was cancelled: nothing to release (and the exception is observed).
            }
        }

        attempts.Clear();
    }
}
