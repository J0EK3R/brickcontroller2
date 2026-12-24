// AdvertisingTransports: the BlueZ D-Bus and the kernel management API implementations of IAdvertisingTransport,
// plus the selection logic of the "auto" setting.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.Linux.BlueZ;
using BrickController2.Linux.Composition;
using BrickController2.PlatformServices.BluetoothLE;
using Microsoft.Extensions.Logging;

namespace BrickController2.Linux.Bluetooth;

/// <summary>
/// Transport that registers one BlueZ <c>LEAdvertisement1</c> per instance. Portable and works without privileges,
/// but every data change is an unregister/register round trip over D-Bus.
/// </summary>
public sealed class BlueZAdvertisingTransport : IAdvertisingTransport
{
    private readonly IBlueZClient _client;

    /// <summary>
    /// Creates the transport.
    /// </summary>
    public BlueZAdvertisingTransport(IBlueZClient client) => _client = client;

    /// <inheritdoc />
    public string Name => "bluez";

    /// <inheritdoc />
    public int MaxInstances => 16; // BlueZ rotates in software; the adapter's real limit is reported on registration errors

    /// <inheritdoc />
    public Task SetAsync(int instance, ushort manufacturerId, byte[] data, AdvertisingInterval interval, TxPowerLevel txPower)
        => _client.RegisterAdvertisementAsync(instance, manufacturerId, data, IntervalMilliseconds(interval));

    /// <inheritdoc />
    public Task RemoveAsync(int instance) => _client.UnregisterAdvertisementAsync(instance);

    /// <summary>
    /// Interval class to milliseconds (Min = the fastest the spec allows for connectable advertising).
    /// </summary>
    public static int IntervalMilliseconds(AdvertisingInterval interval) => interval switch
    {
        AdvertisingInterval.Min => 20,
        AdvertisingInterval.Low => 100,
        AdvertisingInterval.Medium => 250,
        AdvertisingInterval.High => 1000,
        _ => 1285,
    };
}

/// <summary>
/// A synchronous request/reply channel to the kernel management socket (replaceable in tests).
/// </summary>
public interface IMgmtChannel : IDisposable
{
    /// <summary>
    /// Sends a command packet and waits for its Command Complete / Command Status.
    /// </summary>
    /// <param name="packet">Full command packet.</param>
    /// <param name="opcode">Opcode of the command (to match the reply).</param>
    MgmtReply Execute(byte[] packet, ushort opcode);
}

/// <summary>
/// Transport that talks to the kernel management API: the data of an instance is replaced by one command without a
/// D-Bus round trip. Needs CAP_NET_ADMIN. Instance numbers are taken from the top of the controller's range.
/// </summary>
public sealed class MgmtAdvertisingTransport : IAdvertisingTransport, IAdvertisingInstanceCleaner
{
    private readonly IMgmtChannel _channel;
    private readonly ushort _controller;
    private readonly MgmtAdvertisingFeatures _features;
    private readonly ConcurrentDictionary<int, bool> _configured = new();
    private readonly object _lock = new();

    /// <summary>
    /// Creates the transport (see <see cref="TryCreate"/> for the usual way).
    /// </summary>
    public MgmtAdvertisingTransport(IMgmtChannel channel, ushort controller, MgmtAdvertisingFeatures features)
    {
        _channel = channel;
        _controller = controller;
        _features = features;
    }

    /// <inheritdoc />
    public string Name => "mgmt";

    /// <inheritdoc />
    public int MaxInstances => _features.MaxInstances;

    /// <summary>
    /// Reads the advertising features through a channel and builds the transport; null when the controller cannot advertise.
    /// </summary>
    /// <param name="channel">Open management channel.</param>
    /// <param name="controller">Controller index.</param>
    public static MgmtAdvertisingTransport? TryCreate(IMgmtChannel channel, ushort controller)
    {
        var reply = channel.Execute(MgmtProtocol.Command(MgmtProtocol.OpReadAdvertisingFeatures, controller, []), MgmtProtocol.OpReadAdvertisingFeatures);
        if (reply.Status != 0 || MgmtProtocol.ParseAdvertisingFeatures(reply.Parameters) is not { MaxInstances: > 0 } features)
        {
            return null;
        }

        return new MgmtAdvertisingTransport(channel, controller, features);
    }

    /// <inheritdoc />
    public bool RemoveIfPresent(int instance)
    {
        lock (_lock)
        {
            _configured.TryRemove(instance, out _);
            var reply = _channel.Execute(MgmtProtocol.RemoveAdvertising(_controller, (byte)instance), MgmtProtocol.OpRemoveAdvertising);
            if (reply.Status == StatusInvalidParameters)
            {
                return false;
            }

            Check(reply);
            return true;
        }
    }

    /// <summary>
    /// Kernel status "Failed": returned when the controller refuses a command because it is busy (see <see cref="SetAsync"/>).
    /// </summary>
    private const byte StatusFailed = 0x03;

    /// <summary>
    /// Kernel status "Invalid Parameters": returned when removing an instance that does not exist.
    /// </summary>
    private const byte StatusInvalidParameters = 0x0D;

    /// <summary>
    /// Number of attempts for a command the controller rejects while it is switching scan/advertise state.
    /// </summary>
    private const int BusyAttempts = 6;

    /// <summary>
    /// Pause between two attempts.
    /// </summary>
    private static readonly TimeSpan BusyRetryDelay = TimeSpan.FromMilliseconds(100);

    /// <inheritdoc />
    /// <remarks>
    /// Measured on a Raspberry Pi 5 (BCM43455): when a discovery is started at the same moment, the kernel's
    /// "LE Set Random Address" for the new instance is rejected by the controller ("Command Disallowed" - scanning is
    /// already enabled) and Add Advertising fails with status "Failed". The same command succeeds a few milliseconds
    /// later, so a failed attempt is simply repeated.
    /// </remarks>
    public async Task SetAsync(int instance, ushort manufacturerId, byte[] data, AdvertisingInterval interval, TxPowerLevel txPower)
    {
        var adData = AdvertisementBuilder.Build(manufacturerId, data);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                SetOnce(instance, adData, interval);
                return;
            }
            catch (MgmtCommandException ex) when (ex.Status == StatusFailed && attempt < BusyAttempts)
            {
                await Task.Delay(BusyRetryDelay).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// One attempt to add or update the instance.
    /// </summary>
    private void SetOnce(int instance, byte[] adData, AdvertisingInterval interval)
    {
        lock (_lock)
        {
            try
            {
                if (_features.SupportsIntervals)
                {
                    // parameters once per instance, then only the data: replaces the data of the running instance
                    if (!_configured.ContainsKey(instance))
                    {
                        var units = MgmtProtocol.IntervalUnits(BlueZAdvertisingTransport.IntervalMilliseconds(interval));
                        Check(_channel.Execute(
                            MgmtProtocol.AddExtendedAdvertisingParameters(_controller, (byte)instance, MgmtProtocol.FlagParamIntervals, units, units, 127),
                            MgmtProtocol.OpAddExtAdvParams));
                        _configured[instance] = true;
                    }

                    Check(_channel.Execute(MgmtProtocol.AddExtendedAdvertisingData(_controller, (byte)instance, adData), MgmtProtocol.OpAddExtAdvData));
                }
                else
                {
                    Check(_channel.Execute(MgmtProtocol.AddAdvertising(_controller, (byte)instance, 0, adData), MgmtProtocol.OpAddAdvertising));
                }
            }
            catch
            {
                // the kernel may have lost the instance (adapter reset): the next attempt must send the parameters again
                _configured.TryRemove(instance, out _);
                throw;
            }
        }
    }

    /// <inheritdoc />
    public Task RemoveAsync(int instance)
    {
        lock (_lock)
        {
            _configured.TryRemove(instance, out _);
            var reply = _channel.Execute(MgmtProtocol.RemoveAdvertising(_controller, (byte)instance), MgmtProtocol.OpRemoveAdvertising);
            // an instance whose Add never succeeded is already gone: removing it again is not an error
            if (reply.Status != StatusInvalidParameters)
            {
                Check(reply);
            }
        }

        return Task.CompletedTask;
    }

    private static void Check(MgmtReply reply)
    {
        if (reply.Status != 0)
        {
            throw new MgmtCommandException(reply.Opcode, reply.Status);
        }
    }
}

/// <summary>
/// Management channel over a raw AF_BLUETOOTH / BTPROTO_HCI / HCI_CHANNEL_CONTROL socket (libc P/Invoke).
/// </summary>
public sealed class MgmtSocketChannel : IMgmtChannel
{
    private const int AfBluetooth = 31;
    private const int SockRaw = 3;
    private const int SockCloexec = 0x80000;
    private const int BtProtoHci = 1;
    private const ushort HciDevNone = 0xFFFF;
    private const ushort HciChannelControl = 3;
    private const int SolSocket = 1;
    private const int SoRcvTimeo = 20;

    private readonly int _fd;
    private readonly object _lock = new();

    private MgmtSocketChannel(int fd) => _fd = fd;

    [StructLayout(LayoutKind.Sequential)]
    private struct SockAddrHci
    {
        public ushort Family;
        public ushort Device;
        public ushort Channel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TimeVal
    {
        public long Seconds;
        public long Microseconds;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int socket(int domain, int type, int protocol);

    [DllImport("libc", SetLastError = true)]
    private static extern int bind(int fd, ref SockAddrHci address, int length);

    [DllImport("libc", SetLastError = true)]
    private static extern int setsockopt(int fd, int level, int name, ref TimeVal value, int length);

    [DllImport("libc", SetLastError = true)]
    private static extern nint write(int fd, byte[] buffer, nint count);

    [DllImport("libc", SetLastError = true)]
    private static extern nint read(int fd, byte[] buffer, nint count);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);

    /// <summary>
    /// Opens the control channel; null when the kernel has no Bluetooth socket support or the process lacks CAP_NET_ADMIN.
    /// </summary>
    public static MgmtSocketChannel? TryOpen()
    {
        try
        {
            var fd = socket(AfBluetooth, SockRaw | SockCloexec, BtProtoHci);
            if (fd < 0)
            {
                return null;
            }

            var address = new SockAddrHci { Family = AfBluetooth, Device = HciDevNone, Channel = HciChannelControl };
            var timeout = new TimeVal { Seconds = 2 };
            if (bind(fd, ref address, Marshal.SizeOf<SockAddrHci>()) < 0 || setsockopt(fd, SolSocket, SoRcvTimeo, ref timeout, Marshal.SizeOf<TimeVal>()) < 0)
            {
                close(fd);
                return null;
            }

            return new MgmtSocketChannel(fd);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public MgmtReply Execute(byte[] packet, ushort opcode)
    {
        lock (_lock)
        {
            if (write(_fd, packet, packet.Length) < 0)
            {
                throw new InvalidOperationException("Writing to the management socket failed: errno " + Marshal.GetLastPInvokeError());
            }

            var buffer = new byte[1024];
            for (var i = 0; i < 64; i++)
            {
                var count = (int)read(_fd, buffer, buffer.Length);
                if (count < 0)
                {
                    throw new TimeoutException("No reply from the management socket.");
                }

                // other events (index added, new settings, ...) arrive on the same socket: skip them
                if (MgmtProtocol.ParseReply(buffer.AsSpan(0, count)) is { } reply && reply.Opcode == opcode)
                {
                    return reply;
                }
            }

            throw new TimeoutException("The management socket flooded us with unrelated events.");
        }
    }

    /// <inheritdoc />
    public void Dispose() => close(_fd);
}

/// <summary>
/// Decides which advertising transport the host uses (setting <c>Bluetooth:Advertiser</c>).
/// </summary>
public static class AdvertisingTransportSelector
{
    /// <summary>
    /// Chooses a transport.
    /// </summary>
    /// <param name="kind">Configured preference.</param>
    /// <param name="mgmt">Creates the management transport, or null when the socket cannot be used.</param>
    /// <param name="bluez">Creates the BlueZ transport, or null when the adapter has no advertising manager.</param>
    /// <param name="logger">Logger for the decision.</param>
    public static async Task<IAdvertisingTransport?> SelectAsync(
        AdvertiserKind kind,
        Func<IAdvertisingTransport?> mgmt,
        Func<Task<IAdvertisingTransport?>> bluez,
        ILogger logger)
    {
        IAdvertisingTransport? chosen = null;
        if (kind is AdvertiserKind.Auto or AdvertiserKind.Mgmt)
        {
            chosen = mgmt();
            if (chosen is null && kind == AdvertiserKind.Mgmt)
            {
                logger.LogWarning("Advertiser 'mgmt' requested but the management socket cannot be used (needs CAP_NET_ADMIN)");
            }
        }

        if (chosen is null && kind != AdvertiserKind.Mgmt)
        {
            chosen = await bluez().ConfigureAwait(false);
        }

        logger.LogInformation("Advertising transport: {Transport}", chosen?.Name ?? "none (advertising devices unavailable)");
        return chosen;
    }
}

/// <summary>
/// A management command that the kernel answered with a non-zero status.
/// </summary>
public sealed class MgmtCommandException : InvalidOperationException
{
    /// <summary>
    /// Creates the exception for a failed command.
    /// </summary>
    /// <param name="opcode">Command opcode.</param>
    /// <param name="status">Management status code.</param>
    public MgmtCommandException(ushort opcode, byte status)
        : base($"Management command 0x{opcode:X4} failed: {MgmtProtocol.StatusText(status)}")
    {
        Status = status;
    }

    /// <summary>
    /// Management status code of the reply.
    /// </summary>
    public byte Status { get; }
}
