// StickProbe: a one-shot HELLO probe of exactly one candidate port, independent of the connection the host advertises through.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.PlatformServices.BluetoothLE.UsbStick;
using Microsoft.Extensions.Logging;

namespace BrickController2.Linux.UsbStick;

/// <summary>
/// What a probe (or the connection of the host) found on one stick.
/// </summary>
public enum StickCandidateState
{
    /// <summary>
    /// Not asked yet (the list only reads sysfs; nothing was opened).
    /// </summary>
    Unknown,

    /// <summary>
    /// The host advertises through this stick; the answer comes from the open connection, the port is not opened a second time.
    /// </summary>
    InUse,

    /// <summary>
    /// Answered HELLO with the BC2 magic and a protocol the host speaks.
    /// </summary>
    Bc2Firmware,

    /// <summary>
    /// Answered with the BC2 magic but with a protocol version the host does not speak.
    /// </summary>
    Incompatible,

    /// <summary>
    /// No (valid) answer: foreign firmware, the ROM bootloader, a chip that is still booting, or a stick without any firmware.
    /// </summary>
    NoAnswer,

    /// <summary>
    /// The port could not be opened (another process holds it).
    /// </summary>
    Busy,

    /// <summary>
    /// A flash job writes this stick right now.
    /// </summary>
    Flashing,
}

/// <summary>
/// Result of one probe.
/// </summary>
/// <param name="State">What was found.</param>
/// <param name="Firmware">Firmware version when the stick answered.</param>
/// <param name="Protocol">Protocol version as major.minor when the stick answered.</param>
/// <param name="DeviceId">Bluetooth address the firmware reports (not the USB MAC).</param>
public sealed record StickProbeResult(StickCandidateState State, string? Firmware = null, string? Protocol = null, string? DeviceId = null);

/// <summary>
/// Asks one candidate "who are you" with the HELLO handshake of the shared connection (magic check and protocol check included, no
/// code of its own for the protocol). It is a throw-away <see cref="UsbStickConnection"/> that sees only this port, so it can never
/// touch the stick the host uses, and it is closed right afterwards. Probes run one at a time.
/// </summary>
public sealed class StickProbe
{
    private readonly IStickDirectory _directory;
    private readonly ILoggerFactory _loggers;
    private readonly SemaphoreSlim _one = new(1, 1);

    /// <summary>
    /// Creates the probe.
    /// </summary>
    /// <param name="directory">Creates the transport of a candidate.</param>
    /// <param name="loggers">Logger factory.</param>
    public StickProbe(IStickDirectory directory, ILoggerFactory loggers)
    {
        _directory = directory;
        _loggers = loggers;
    }

    /// <summary>
    /// Probes one candidate.
    /// </summary>
    /// <param name="candidate">The candidate.</param>
    /// <param name="cancellationToken">Cancels the probe.</param>
    public async Task<StickProbeResult> ProbeAsync(StickCandidate candidate, CancellationToken cancellationToken = default)
    {
        await _one.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var transport = new OpenRecordingTransport(_directory.CreateTransport(candidate));
            using var connection = new UsbStickConnection(new SingleTransportLocator(transport), _loggers.CreateLogger<UsbStickConnection>());
            if (await connection.TryConnectAsync(forceProbe: true, cancellationToken).ConfigureAwait(false) && connection.Info is { } info)
            {
                return new StickProbeResult(StickCandidateState.Bc2Firmware, info.FirmwareVersion, $"{info.ProtoMajor}.{info.ProtoMinor}", info.DeviceId);
            }

            if (connection.Status.State == UsbStickState.Incompatible)
            {
                return new StickProbeResult(StickCandidateState.Incompatible);
            }

            return new StickProbeResult(transport.OpenFailed ? StickCandidateState.Busy : StickCandidateState.NoAnswer);
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>
    /// A locator that offers exactly one transport (once).
    /// </summary>
    private sealed class SingleTransportLocator(IStickTransport transport) : IStickLocator
    {
        public IEnumerable<IStickTransport> EnumerateCandidates()
        {
            yield return transport;
        }

        public IReadOnlyList<string> ListCandidatePortNames() => [transport.Name];
    }

    /// <summary>
    /// Passes everything to the real transport and remembers that opening it failed (the connection only logs that).
    /// </summary>
    private sealed class OpenRecordingTransport(IStickTransport inner) : IStickTransport
    {
        public bool OpenFailed { get; private set; }

        public string Name => inner.Name;

        public event Action<byte[]>? DataReceived
        {
            add => inner.DataReceived += value;
            remove => inner.DataReceived -= value;
        }

        public event Action? Disconnected
        {
            add => inner.Disconnected += value;
            remove => inner.Disconnected -= value;
        }

        public void Open()
        {
            try
            {
                inner.Open();
            }
            catch (Exception)
            {
                OpenFailed = true;
                throw;
            }
        }

        public void Close() => inner.Close();

        public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken) => inner.WriteAsync(data, cancellationToken);

        public void Dispose() => inner.Dispose();
    }
}
