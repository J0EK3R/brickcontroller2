// AdvertisingTransports: the BlueZ D-Bus and the kernel management API implementations of IAdvertisingTransport,
// plus the selection logic of the "auto" setting.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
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
    /// <remarks>
    /// The kind of the telegram decides: whitened telegrams (all but CaDA Rev2) are registered as a non-connectable
    /// <c>broadcast</c> so that BlueZ adds no Flags field and the data starts at PDU byte 12; CaDA Rev2 is registered as
    /// <c>peripheral</c> (BlueZ then adds Flags only while the adapter is discoverable, which the Rev2 car does not need).
    /// </remarks>
    public Task SetAsync(int instance, ushort manufacturerId, byte[] data, AdvertisingInterval interval, TxPowerLevel txPower)
        => _client.RegisterAdvertisementAsync(instance, manufacturerId, data, IntervalMilliseconds(interval), AdvertisingKinds.Of(manufacturerId, data) == AdvertisingKind.Connectable);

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
    private readonly object _lock = new();
    private readonly Dictionary<int, TrackedInstance> _tracked = new();
    private readonly Func<TimeSpan> _clock;
    private readonly bool _runTimer;
    private Thread? _keepAliveThread;

    /// <summary>
    /// Lifetime the kernel gives every instance, in seconds (timeout field of the parameters). When the process dies or hangs
    /// the kernel removes the instance on its own after this time, so the last telegram (a motor command) cannot stay on air.
    /// </summary>
    public const ushort KernelTimeoutSeconds = 3;

    /// <summary>
    /// How often an instance that got no data command meanwhile is refreshed (a third of the kernel timeout).
    /// </summary>
    public static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(1);

    /// <summary>
    /// What the keep-alive needs to send an instance again.
    /// </summary>
    private sealed record TrackedInstance(byte[] AdData, AdvertisingInterval Interval, TimeSpan LastSent);

    /// <summary>
    /// Creates the transport (see <see cref="TryCreate"/> for the usual way).
    /// </summary>
    /// <param name="channel">Open management channel.</param>
    /// <param name="controller">Controller index.</param>
    /// <param name="features">Advertising features of the controller.</param>
    /// <param name="clock">Monotonic clock (tests pass a fake one), default: a stopwatch.</param>
    /// <param name="runTimer">False in tests that call <see cref="KeepAliveOnce"/> themselves.</param>
    public MgmtAdvertisingTransport(IMgmtChannel channel, ushort controller, MgmtAdvertisingFeatures features, Func<TimeSpan>? clock = null, bool runTimer = true)
    {
        _channel = channel;
        _controller = controller;
        _features = features;
        _clock = clock ?? (() => Stopwatch.GetElapsedTime(0));
        _runTimer = runTimer;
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
    /// <param name="clock">Monotonic clock (tests), default: a stopwatch.</param>
    /// <param name="runTimer">False in tests that call <see cref="KeepAliveOnce"/> themselves.</param>
    public static MgmtAdvertisingTransport? TryCreate(IMgmtChannel channel, ushort controller, Func<TimeSpan>? clock = null, bool runTimer = true)
    {
        var reply = channel.Execute(MgmtProtocol.Command(MgmtProtocol.OpReadAdvertisingFeatures, controller, []), MgmtProtocol.OpReadAdvertisingFeatures);
        if (reply.Status != 0 || MgmtProtocol.ParseAdvertisingFeatures(reply.Parameters) is not { MaxInstances: > 0 } features)
        {
            return null;
        }

        return new MgmtAdvertisingTransport(channel, controller, features, clock, runTimer);
    }

    /// <inheritdoc />
    public bool RemoveIfPresent(int instance)
    {
        lock (_lock)
        {
            _tracked.Remove(instance); // first: a keep-alive that runs next must not re-create the instance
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
    /// Kernel status "Busy": returned while another advertising related command (Set LE) is pending.
    /// </summary>
    private const byte StatusBusy = 0x0A;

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
            catch (MgmtCommandException ex) when (ex.Status is StatusFailed or StatusBusy && attempt < BusyAttempts)
            {
                await Task.Delay(BusyRetryDelay).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// One attempt to add or update the instance, remembered for the keep-alive when it worked.
    /// </summary>
    private void SetOnce(int instance, byte[] adData, AdvertisingInterval interval)
    {
        lock (_lock)
        {
            Send(instance, adData, interval);
            _tracked[instance] = new TrackedInstance(adData, interval, _clock());
            StartTimer();
        }
    }

    /// <summary>
    /// Sends parameters and data of an instance (caller holds the lock).
    /// </summary>
    /// <remarks>
    /// Kernel v6.12 (net/bluetooth/mgmt.c, hci_core.c, hci_sync.c), checked: the lifetime of an instance is
    /// <c>timeout</c> seconds, counted down in <c>hci_schedule_adv_instance_sync</c> by the rotation duration (default 2 s) every time
    /// the instance is scheduled, and the instance is removed (Advertising Removed event, advertising disabled when it was the last
    /// one) when the remaining time is zero. <c>Add Extended Advertising Data</c> does NOT reset the lifetime, it even consumes
    /// a duration for the instance it restarts, so with frequent updates the instance would die within seconds. Only a new
    /// <c>Add Extended Advertising Parameters</c> (<c>hci_add_adv_instance</c> on an existing instance) sets
    /// <c>timeout</c> and <c>remaining_time</c> again; it clears the data buffer, hence the data command always follows at once
    /// (nothing is sent to the controller in between). Parameters followed by data therefore is the refresh and also re-creates an
    /// instance that has expired. The data command restarts the advertising of the instance (a short gap and an immediate
    /// telegram), exactly like every ordinary update. For a single instance timeout and duration only interact in that the expiry
    /// timer fires every duration and removes the instance when the remaining time is used up.
    /// </remarks>
    private void Send(int instance, byte[] adData, AdvertisingInterval interval)
    {
        if (_features.SupportsIntervals)
        {
            var units = MgmtProtocol.IntervalUnits(BlueZAdvertisingTransport.IntervalMilliseconds(interval));
            Check(_channel.Execute(
                MgmtProtocol.AddExtendedAdvertisingParameters(_controller, (byte)instance, MgmtProtocol.FlagParamIntervals, units, units, 127, KernelTimeoutSeconds),
                MgmtProtocol.OpAddExtAdvParams));
            Check(_channel.Execute(MgmtProtocol.AddExtendedAdvertisingData(_controller, (byte)instance, adData), MgmtProtocol.OpAddExtAdvData));
        }
        else
        {
            // one command carries data and timeout and resets the lifetime
            Check(_channel.Execute(MgmtProtocol.AddAdvertising(_controller, (byte)instance, 0, adData, KernelTimeoutSeconds), MgmtProtocol.OpAddAdvertising));
        }
    }

    /// <summary>
    /// Starts the keep-alive thread when the first instance is tracked. A dedicated thread, not a pool timer: a busy or
    /// starved thread pool must never delay the refresh that keeps a held telegram alive.
    /// </summary>
    private void StartTimer()
    {
        if (_runTimer && _keepAliveThread is null)
        {
            _keepAliveThread = new Thread(KeepAliveLoop) { IsBackground = true, Name = "bc2-adv-keepalive" };
            _keepAliveThread.Start();
        }
    }

    /// <summary>
    /// Refreshes the tracked instances once per keep-alive interval for as long as the process lives.
    /// </summary>
    private void KeepAliveLoop()
    {
        while (true)
        {
            Thread.Sleep(KeepAliveInterval);
            try
            {
                KeepAliveOnce();
            }
            catch (Exception)
            {
                // KeepAliveOnce already tolerates command failures; anything else must not end the thread, the next tick tries again
            }
        }
    }

    /// <summary>
    /// Refreshes every tracked instance that got no command for half a keep-alive interval (a tick follows every full interval,
    /// so an update that was just sent does not delay the next refresh by almost two intervals), so a value that is merely held does not
    /// run into the kernel timeout. Runs under the same lock as every other command: a stop that removed the instance before
    /// has also untracked it, so nothing is re-created after a stop. A failed refresh (for example "Failed" while a scan starts)
    /// is only retried at the next tick; the kernel timeout leaves room for two missed ticks.
    /// </summary>
    /// <returns>The number of instances that were refreshed.</returns>
    public int KeepAliveOnce()
    {
        var refreshed = 0;
        lock (_lock)
        {
            var now = _clock();
            foreach (var (instance, tracked) in _tracked.ToList())
            {
                if (now - tracked.LastSent < KeepAliveInterval / 2)
                {
                    continue;
                }

                try
                {
                    Send(instance, tracked.AdData, tracked.Interval);
                    _tracked[instance] = tracked with { LastSent = now };
                    refreshed++;
                }
                catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
                {
                    // retried at the next tick (MgmtCommandException derives from InvalidOperationException)
                }
            }
        }

        return refreshed;
    }

    /// <inheritdoc />
    public Task RemoveAsync(int instance)
    {
        lock (_lock)
        {
            _tracked.Remove(instance); // first: a keep-alive that runs next must not re-create the instance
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
            if (chosen is not null && kind == AdvertiserKind.Auto)
            {
                logger.LogWarning("Advertising falls back to BlueZ: every data change is an unregister/register round trip over D-Bus (slow for motor control) and the advertising interval is only a request. Run the service with CAP_NET_ADMIN to use the management transport");
            }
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
