// LibcSerial: the few libc calls the Linux serial transport of the USB stick needs (raw tty, poll, modem control lines).
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace BrickController2.Linux.UsbStick;

/// <summary>
/// A raw (8N1, no echo, no flow control) tty. The seam between <see cref="LinuxSerialStickTransport"/> and the operating
/// system: the real implementation is <see cref="TtyPort"/>, tests also use a fake to check the order of the calls.
/// </summary>
internal interface ITtyPort : IDisposable
{
    /// <summary>
    /// Opens the device without ever raising DTR or RTS for longer than the kernel does on its own, and drops pending input.
    /// </summary>
    void Open();

    /// <summary>
    /// Waits up to <paramref name="timeoutMs"/> for input and copies what arrived.
    /// </summary>
    /// <param name="buffer">Destination.</param>
    /// <param name="timeoutMs">Longest wait in milliseconds.</param>
    /// <returns>The number of bytes (0 on timeout) or -1 when the device is gone (hang-up, I/O error).</returns>
    int Read(Span<byte> buffer, int timeoutMs);

    /// <summary>
    /// Writes all bytes (waits while the kernel buffer is full).
    /// </summary>
    /// <param name="data">Bytes to send.</param>
    /// <param name="timeoutMs">Longest wait for buffer space per chunk.</param>
    /// <exception cref="IOException">The device is gone or does not accept data.</exception>
    void Write(ReadOnlySpan<byte> data, int timeoutMs);
}

/// <summary>
/// <see cref="ITtyPort"/> on a file descriptor (libc P/Invoke). Not <c>System.IO.Ports</c>: that class raises DTR and RTS
/// in its own way and offers no way to prevent it, while certain DTR/RTS sequences reset the ESP32-S3 or put it into its ROM
/// bootloader (protocol.md section 9 of the stick firmware).
/// </summary>
internal sealed class TtyPort : ITtyPort
{
    // open(2) flags (identical on x86-64 and arm64 Linux)
    private const int ORdwr = 0x2;
    private const int ONoctty = 0x100;
    private const int ONonblock = 0x800;
    private const int OCloexec = 0x80000;

    // poll(2) events
    private const short PollIn = 0x1;
    private const short PollOut = 0x4;
    private const short PollErr = 0x8;
    private const short PollHup = 0x10;
    private const short PollNval = 0x20;

    // errno values
    private const int Eagain = 11;
    private const int Eintr = 4;

    // termios: c_cflag is the third 32 bit word; the structure is 60 bytes on glibc, 64 are reserved to be safe
    private const int TermiosSize = 64;
    private const int CflagOffset = 8;
    private const int Clocal = 0x800;
    private const int Cread = 0x80;
    private const int Tcsanow = 0;
    private const int Tcifl = 0; // TCIFLUSH: discard unread input

    // ioctl: clear the modem control lines DTR (0x002) and RTS (0x004)
    private const uint TiocmBic = 0x5417;
    private const int TiocmDtr = 0x002;
    private const int TiocmRts = 0x004;

    private readonly string _path;
    private int _fd = -1;

    /// <summary>
    /// Creates the port object; nothing is opened yet.
    /// </summary>
    /// <param name="path">Device node, for example /dev/ttyACM1.</param>
    public TtyPort(string path)
    {
        _path = path;
    }

    /// <inheritdoc />
    public void Open()
    {
        var fd = open(_path, ORdwr | ONoctty | ONonblock | OCloexec);
        if (fd < 0)
        {
            throw new IOException($"Cannot open {_path}: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}");
        }

        try
        {
            ConfigureRaw(fd);
            // the kernel raised DTR and RTS when the device was opened (cdc-acm): take them down at once
            var lines = TiocmDtr | TiocmRts;
            ioctl(fd, TiocmBic, ref lines); // not every tty has modem lines (a pty has none): the error is harmless
            tcflush(fd, Tcifl);
        }
        catch
        {
            close(fd);
            throw;
        }

        _fd = fd;
    }

    /// <inheritdoc />
    public int Read(Span<byte> buffer, int timeoutMs)
    {
        var fd = _fd;
        if (fd < 0)
        {
            return -1;
        }

        var events = Poll(fd, PollIn, timeoutMs);
        if (events < 0)
        {
            return -1;
        }

        if ((events & PollIn) == 0)
        {
            // nothing to read: a hang-up or error without data means the device is gone
            return (events & (PollHup | PollErr | PollNval)) != 0 ? -1 : 0;
        }

        var n = read(fd, ref MemoryMarshal.GetReference(buffer), (nuint)buffer.Length);
        if (n >= 0)
        {
            return n == 0 ? -1 : (int)n; // end of file on a tty is a hang-up
        }

        var errno = Marshal.GetLastPInvokeError();
        return errno is Eagain or Eintr ? 0 : -1;
    }

    /// <inheritdoc />
    public void Write(ReadOnlySpan<byte> data, int timeoutMs)
    {
        var fd = _fd;
        if (fd < 0)
        {
            throw new IOException("The serial port is not open.");
        }

        var offset = 0;
        while (offset < data.Length)
        {
            var rest = data[offset..];
            var n = write(fd, in MemoryMarshal.GetReference(rest), (nuint)rest.Length);
            if (n >= 0)
            {
                offset += (int)n;
                continue;
            }

            var errno = Marshal.GetLastPInvokeError();
            if (errno == Eintr)
            {
                continue;
            }

            if (errno != Eagain)
            {
                throw new IOException($"Writing to {_path} failed: {new Win32Exception(errno).Message}");
            }

            // the kernel buffer is full: wait for room
            var events = Poll(fd, PollOut, timeoutMs);
            if (events < 0 || (events & (PollHup | PollErr | PollNval)) != 0 || (events & PollOut) == 0)
            {
                throw new IOException($"{_path} does not accept data.");
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        var fd = System.Threading.Interlocked.Exchange(ref _fd, -1);
        if (fd >= 0)
        {
            close(fd);
        }
    }

    /// <summary>
    /// Raw mode, receiver on, modem control lines ignored (no hang-up signal handling by the line discipline).
    /// </summary>
    private void ConfigureRaw(int fd)
    {
        var termios = Marshal.AllocHGlobal(TermiosSize);
        try
        {
            if (tcgetattr(fd, termios) != 0)
            {
                // not a terminal at all (the tests also use a plain pty): nothing to configure
                return;
            }

            cfmakeraw(termios);
            Marshal.WriteInt32(termios, CflagOffset, Marshal.ReadInt32(termios, CflagOffset) | Clocal | Cread);
            if (tcsetattr(fd, Tcsanow, termios) != 0)
            {
                throw new IOException($"Cannot configure {_path}: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}");
            }
        }
        finally
        {
            Marshal.FreeHGlobal(termios);
        }
    }

    /// <summary>
    /// poll(2) on one descriptor.
    /// </summary>
    /// <returns>The returned events (0 on timeout) or -1 on an unexpected error.</returns>
    private static int Poll(int fd, short events, int timeoutMs)
    {
        var entry = new PollFd { Fd = fd, Events = events };
        while (true)
        {
            var rc = poll(ref entry, 1, timeoutMs);
            if (rc >= 0)
            {
                return rc == 0 ? 0 : entry.Revents;
            }

            if (Marshal.GetLastPInvokeError() != Eintr)
            {
                return -1;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);

    [DllImport("libc", SetLastError = true)]
    private static extern nint read(int fd, ref byte buffer, nuint count);

    [DllImport("libc", SetLastError = true)]
    private static extern nint write(int fd, ref readonly byte buffer, nuint count);

    [DllImport("libc", SetLastError = true)]
    private static extern int poll(ref PollFd fds, nuint count, int timeout);

    [DllImport("libc", SetLastError = true)]
    private static extern int tcgetattr(int fd, IntPtr termios);

    [DllImport("libc", SetLastError = true)]
    private static extern int tcsetattr(int fd, int action, IntPtr termios);

    [DllImport("libc")]
    private static extern void cfmakeraw(IntPtr termios);

    [DllImport("libc", SetLastError = true)]
    private static extern int tcflush(int fd, int queue);

    [DllImport("libc", SetLastError = true)]
    private static extern int ioctl(int fd, uint request, ref int argument);
}
