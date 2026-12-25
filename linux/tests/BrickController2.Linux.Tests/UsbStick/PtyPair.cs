// PtyPair: a pseudo terminal pair for tests; the slave side is what the Linux serial transport opens, the master side plays the stick.
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace BrickController2.Linux.Tests.UsbStick;

/// <summary>
/// A pty: <see cref="SlavePath"/> behaves like /dev/ttyACM*, the test reads and writes the other end with <see cref="Read"/> and <see cref="Write"/>.
/// </summary>
internal sealed class PtyPair : IDisposable
{
    private int _master;

    /// <summary>
    /// Opens a new pair.
    /// </summary>
    public PtyPair()
    {
        _master = posix_openpt(0x2 | 0x100); // O_RDWR | O_NOCTTY
        if (_master < 0 || grantpt(_master) != 0 || unlockpt(_master) != 0)
        {
            throw new IOException("No pseudo terminal available.");
        }

        var name = new StringBuilder(128);
        if (ptsname_r(_master, name, (nuint)name.Capacity) != 0)
        {
            throw new IOException("ptsname_r failed.");
        }

        SlavePath = name.ToString();
    }

    /// <summary>
    /// Device node of the slave end.
    /// </summary>
    public string SlavePath { get; }

    /// <summary>
    /// Writes bytes towards the host side.
    /// </summary>
    public void Write(byte[] data) => write(_master, data, (nuint)data.Length);

    /// <summary>
    /// Reads what the host side wrote (blocks up to <paramref name="timeoutMs"/>); empty array on timeout.
    /// </summary>
    public byte[] Read(int timeoutMs)
    {
        var entry = new PollFd { Fd = _master, Events = 1 };
        if (poll(ref entry, 1, timeoutMs) <= 0)
        {
            return [];
        }

        var buffer = new byte[512];
        var n = read(_master, buffer, (nuint)buffer.Length);
        return n <= 0 ? [] : buffer[..(int)n];
    }

    /// <summary>
    /// Closes the master end: the slave sees a hang-up, like a cable that was pulled.
    /// </summary>
    public void CloseMaster()
    {
        var master = System.Threading.Interlocked.Exchange(ref _master, -1);
        if (master >= 0)
        {
            close(master);
        }
    }

    /// <inheritdoc />
    public void Dispose() => CloseMaster();

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [DllImport("libc")] private static extern int posix_openpt(int flags);
    [DllImport("libc")] private static extern int grantpt(int fd);
    [DllImport("libc")] private static extern int unlockpt(int fd);
    [DllImport("libc")] private static extern int ptsname_r(int fd, StringBuilder buffer, nuint size);
    [DllImport("libc")] private static extern nint write(int fd, byte[] buffer, nuint count);
    [DllImport("libc")] private static extern nint read(int fd, byte[] buffer, nuint count);
    [DllImport("libc")] private static extern int close(int fd);
    [DllImport("libc")] private static extern int poll(ref PollFd fds, nuint count, int timeout);
}
