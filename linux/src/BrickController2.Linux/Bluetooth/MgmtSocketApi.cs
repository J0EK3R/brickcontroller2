// MgmtSocketApi: the thin libc seam under MgmtSocketChannel (write, receive, close of the raw management socket),
// so that the channel logic can be tested with a scripted fake kernel.
using System;
using System.Runtime.InteropServices;

namespace BrickController2.Linux.Bluetooth;

/// <summary>
/// The few socket calls the management channel needs. Failures are reported as negative errno values, never as exceptions.
/// </summary>
public interface IMgmtSocketApi : IDisposable
{
    /// <summary>
    /// Writes one command packet.
    /// </summary>
    /// <param name="packet">Full command packet.</param>
    /// <returns>The number of bytes written, or the negative errno.</returns>
    int Write(byte[] packet);

    /// <summary>
    /// Receives one packet (event or reply), optionally waiting for it.
    /// </summary>
    /// <param name="buffer">Receives the packet.</param>
    /// <param name="timeout">How long to wait for a packet; zero polls without blocking.</param>
    /// <returns>The packet length, 0 when nothing arrived in time, or the negative errno.</returns>
    int Receive(byte[] buffer, TimeSpan timeout);
}

/// <summary>
/// The real implementation: libc calls on an AF_BLUETOOTH / BTPROTO_HCI / HCI_CHANNEL_CONTROL socket.
/// </summary>
public sealed class LibcMgmtSocketApi : IMgmtSocketApi
{
    private const int AfBluetooth = 31;
    private const int SockRaw = 3;
    private const int SockCloexec = 0x80000;
    private const int BtProtoHci = 1;
    private const ushort HciDevNone = 0xFFFF;
    private const ushort HciChannelControl = 3;
    private const int MsgDontWait = 0x40;
    private const short PollIn = 1;
    private const int Eintr = 4;
    private const int Eagain = 11;

    private readonly int _fd;

    private LibcMgmtSocketApi(int fd) => _fd = fd;

    [StructLayout(LayoutKind.Sequential)]
    private struct SockAddrHci
    {
        public ushort Family;
        public ushort Device;
        public ushort Channel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int socket(int domain, int type, int protocol);

    [DllImport("libc", SetLastError = true)]
    private static extern int bind(int fd, ref SockAddrHci address, int length);

    [DllImport("libc", SetLastError = true)]
    private static extern nint write(int fd, byte[] buffer, nint count);

    [DllImport("libc", SetLastError = true)]
    private static extern nint recv(int fd, byte[] buffer, nint count, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int poll(ref PollFd fds, ulong count, int timeoutMs);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);

    /// <summary>
    /// Opens the control socket; null when the kernel has no Bluetooth socket support or the process lacks CAP_NET_ADMIN.
    /// </summary>
    public static LibcMgmtSocketApi? TryOpen()
    {
        try
        {
            var fd = socket(AfBluetooth, SockRaw | SockCloexec, BtProtoHci);
            if (fd < 0)
            {
                return null;
            }

            var address = new SockAddrHci { Family = AfBluetooth, Device = HciDevNone, Channel = HciChannelControl };
            if (bind(fd, ref address, Marshal.SizeOf<SockAddrHci>()) < 0)
            {
                close(fd);
                return null;
            }

            return new LibcMgmtSocketApi(fd);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public int Write(byte[] packet)
    {
        while (true)
        {
            var written = (int)write(_fd, packet, packet.Length);
            if (written >= 0)
            {
                return written;
            }

            var errno = Marshal.GetLastPInvokeError();
            if (errno != Eintr)
            {
                return -errno;
            }
        }
    }

    /// <inheritdoc />
    public int Receive(byte[] buffer, TimeSpan timeout)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (true)
        {
            var count = (int)recv(_fd, buffer, buffer.Length, MsgDontWait);
            if (count >= 0)
            {
                return count;
            }

            var errno = Marshal.GetLastPInvokeError();
            if (errno is not (Eagain or Eintr))
            {
                return -errno;
            }

            // nothing queued (or interrupted): wait for the rest of the time, then look again
            var remaining = (int)Math.Max(0, deadline - Environment.TickCount64);
            if (remaining == 0 && errno == Eagain)
            {
                return 0;
            }

            var pollFd = new PollFd { Fd = _fd, Events = PollIn };
            var ready = poll(ref pollFd, 1, remaining);
            if (ready == 0)
            {
                return 0;
            }

            if (ready < 0 && Marshal.GetLastPInvokeError() is var pollErrno && pollErrno != Eintr)
            {
                return -pollErrno;
            }
        }
    }

    /// <inheritdoc />
    public void Dispose() => close(_fd);
}
