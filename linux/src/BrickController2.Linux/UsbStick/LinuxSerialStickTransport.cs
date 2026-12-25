// LinuxSerialStickTransport: IStickTransport on a Linux tty (/dev/ttyACM*) with a dedicated read thread.
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.PlatformServices.BluetoothLE.UsbStick;

namespace BrickController2.Linux.UsbStick;

/// <summary>
/// <see cref="IStickTransport"/> on top of a Linux serial device. Thin on purpose: framing, requests and the keep-alive live in
/// the shared stick code, this class only moves bytes and tells when the device went away.
/// <para>
/// The port is opened raw and with DTR and RTS taken down at once (see <see cref="TtyPort"/>); the control lines are never set
/// afterwards. Reading happens on its own thread (poll with a short timeout so a close is noticed quickly), not on the thread pool,
/// which may be busy with other work while the stick needs its answers within a few hundred milliseconds.
/// </para>
/// </summary>
internal sealed class LinuxSerialStickTransport : IStickTransport
{
    // how long a read waits before it looks at the closing flag again
    private const int ReadPollMs = 100;

    // how long a write may wait for room in the kernel buffer
    private const int WritePollMs = 500;

    private const int ReadBufferSize = 256;

    private readonly string _path;
    private readonly ITtyPort _port;
    private readonly object _writeLock = new();
    private Thread? _reader;
    private int _closing;

    /// <summary>
    /// Creates the transport for a device node.
    /// </summary>
    /// <param name="path">Device node, for example /dev/ttyACM1.</param>
    /// <param name="port">The tty to use; null opens the real device (tests pass a fake).</param>
    public LinuxSerialStickTransport(string path, ITtyPort? port = null)
    {
        _path = path;
        _port = port ?? new TtyPort(path);
    }

    /// <inheritdoc />
    public string Name => _path;

    /// <inheritdoc />
    public event Action<byte[]>? DataReceived;

    /// <inheritdoc />
    public event Action? Disconnected;

    /// <inheritdoc />
    public void Open()
    {
        _port.Open();
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "UsbStickRead" };
        _reader.Start();
    }

    /// <inheritdoc />
    public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            // frames are tiny (at most 66 bytes): a synchronous write is as cheap as the hop to another thread
            lock (_writeLock)
            {
                _port.Write(data.Span, WritePollMs);
            }

            return Task.CompletedTask;
        }
        catch (IOException ex)
        {
            return Task.FromException(ex);
        }
    }

    /// <inheritdoc />
    public void Close()
    {
        // an intentional close is not reported as a disconnect
        Interlocked.Exchange(ref _closing, 1);
        var reader = _reader;
        if (reader is not null && reader != Thread.CurrentThread)
        {
            reader.Join(TimeSpan.FromSeconds(2));
        }

        _port.Dispose();
    }

    /// <inheritdoc />
    public void Dispose() => Close();

    /// <summary>
    /// Reads until the port is closed; a device that disappeared is reported once through <see cref="Disconnected"/>.
    /// </summary>
    private void ReadLoop()
    {
        var buffer = new byte[ReadBufferSize];
        while (Volatile.Read(ref _closing) == 0)
        {
            int count;
            try
            {
                count = _port.Read(buffer, ReadPollMs);
            }
            catch (Exception)
            {
                count = -1;
            }

            if (count < 0)
            {
                ReportDisconnect();
                return;
            }

            if (count > 0)
            {
                DataReceived?.Invoke(buffer.AsSpan(0, count).ToArray());
            }
        }
    }

    /// <summary>
    /// Raises <see cref="Disconnected"/> once, unless the port is being closed on purpose.
    /// </summary>
    private void ReportDisconnect()
    {
        if (Interlocked.Exchange(ref _closing, 1) == 0)
        {
            Disconnected?.Invoke();
        }
    }
}
