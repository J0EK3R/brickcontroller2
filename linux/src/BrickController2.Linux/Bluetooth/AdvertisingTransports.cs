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

    /// <summary>
    /// True while the kernel reported (Discovering event) that a scan is running on the controller; the answer may be a few
    /// hundred milliseconds old. Channels that do not see events report false (the transport then learns from failed commands).
    /// </summary>
    /// <param name="controller">Controller index.</param>
    bool IsDiscovering(ushort controller) => false;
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
    private readonly ILogger? _logger;
    private Thread? _keepAliveThread;

    // state of the scan workaround, guarded by _lock (see SendAdaptive)
    private bool _connectable;          // the instances are currently sent with the connectable flag
    private bool _scanNeedsConnectable; // learned: this controller refuses non-connectable data while it scans
    private TimeSpan? _lastProbe;       // when a return to non-connectable was tried last; null = due at once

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
    /// <param name="logger">Logger for the switches between connectable and non-connectable (optional).</param>
    public MgmtAdvertisingTransport(IMgmtChannel channel, ushort controller, MgmtAdvertisingFeatures features, Func<TimeSpan>? clock = null, bool runTimer = true, ILogger? logger = null)
    {
        _logger = logger;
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
    /// <param name="logger">Logger for the switches between connectable and non-connectable (optional).</param>
    public static MgmtAdvertisingTransport? TryCreate(IMgmtChannel channel, ushort controller, Func<TimeSpan>? clock = null, bool runTimer = true, ILogger? logger = null)
    {
        var reply = channel.Execute(MgmtProtocol.Command(MgmtProtocol.OpReadAdvertisingFeatures, controller, []), MgmtProtocol.OpReadAdvertisingFeatures);
        if (reply.Status != 0 || MgmtProtocol.ParseAdvertisingFeatures(reply.Parameters) is not { MaxInstances: > 0 } features)
        {
            return null;
        }

        return new MgmtAdvertisingTransport(channel, controller, features, clock, runTimer, logger);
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
    /// Measured on a Raspberry Pi 5 (BCM43455): while LE scanning is enabled the kernel's "LE Set Random Address" for a
    /// non-connectable instance (a fresh non-resolvable private address) is rejected by the controller ("Command Disallowed")
    /// and the data command fails with status "Failed"; the kernel then removes the instance. A scan lasts seconds, so repeating
    /// the same command does not help. <see cref="SendAdaptive"/> therefore repeats it at once as a connectable instance
    /// (public address, no random address needed); the repetitions here only cover short busy phases of the controller
    /// (a scan that is just being switched on or off).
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
            SendAdaptive(instance, adData, interval);
            _tracked[instance] = new TrackedInstance(adData, interval, _clock());
            StartTimer();
        }
    }

    /// <summary>
    /// Sends an instance non-connectable, or connectable while a scan makes the controller refuse the non-connectable one
    /// (caller holds the lock). Every path that sends data (updates and keep-alive refreshes) goes through here.
    /// </summary>
    /// <remarks>
    /// Rules: (1) an instance is non-connectable, as before. (2) When that fails with "Failed" it is repeated at once with the
    /// connectable flag; when this works, the transport stays connectable (the other instances follow with their next data
    /// command or refresh). (3) A controller that failed once is remembered: while the kernel reports a scan (Discovering event) the
    /// connectable flag is used straight away, without the failing attempt. (4) Back to non-connectable: when no scan is reported, a
    /// non-connectable attempt is made once per keep-alive interval, at once after the scan ended; if the controller still refuses
    /// it (a scan started by another program that the transport did not see) the connectable attempt follows. Stop, the 3 s kernel
    /// timeout and the keep-alive are not touched. Connectable instances can be connected to by any central in range, the exposure
    /// is limited to the duration of a scan; when a central connects the controller stops that advertising, the next refresh
    /// (at most one keep-alive interval later) starts it again.
    /// </remarks>
    private void SendAdaptive(int instance, byte[] adData, AdvertisingInterval interval)
    {
        var discovering = _channel.IsDiscovering(_controller);
        if (discovering)
        {
            _lastProbe = null; // a probe is due as soon as the scan has ended
        }

        if (_connectable)
        {
            if (!discovering && ProbeDue() && TryNonConnectable(instance, adData, interval))
            {
                return;
            }

            Send(instance, adData, interval, connectable: true);
            return;
        }

        if (discovering && _scanNeedsConnectable)
        {
            Send(instance, adData, interval, connectable: true);
            SwitchTo(connectable: true, "a scan is running");
            return;
        }

        try
        {
            Send(instance, adData, interval, connectable: false);
        }
        catch (MgmtCommandException ex) when (ex.Status == StatusFailed)
        {
            // the kernel removed the instance after the failed data command; create it again, connectable
            Send(instance, adData, interval, connectable: true);
            _scanNeedsConnectable = true;
            _lastProbe = discovering ? null : _clock(); // first return attempt: when the scan ended (event), else one keep-alive interval later
            SwitchTo(connectable: true, "the controller refused a non-connectable instance (scan active)");
        }
    }

    /// <summary>
    /// True when a return to non-connectable may be tried now (at most once per keep-alive interval).
    /// </summary>
    private bool ProbeDue() => _lastProbe is not { } last || _clock() - last >= KeepAliveInterval;

    /// <summary>
    /// Tries the non-connectable form while the transport is connectable.
    /// </summary>
    /// <returns>True when it worked (the transport is non-connectable again); false when the controller still refuses it.</returns>
    private bool TryNonConnectable(int instance, byte[] adData, AdvertisingInterval interval)
    {
        _lastProbe = _clock();
        try
        {
            Send(instance, adData, interval, connectable: false);
        }
        catch (MgmtCommandException ex) when (ex.Status == StatusFailed)
        {
            return false;
        }

        SwitchTo(connectable: false, "no scan is running");
        return true;
    }

    /// <summary>
    /// Records the mode and logs a change once.
    /// </summary>
    private void SwitchTo(bool connectable, string reason)
    {
        if (_connectable == connectable)
        {
            return;
        }

        _connectable = connectable;
        _logger?.LogInformation("Advertising instances are now {Mode}: {Reason}", connectable ? "connectable" : "non-connectable", reason);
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
    private void Send(int instance, byte[] adData, AdvertisingInterval interval, bool connectable)
    {
        var flags = connectable ? MgmtProtocol.FlagConnectable : 0;
        if (_features.SupportsIntervals)
        {
            var units = MgmtProtocol.IntervalUnits(BlueZAdvertisingTransport.IntervalMilliseconds(interval));
            Check(_channel.Execute(
                MgmtProtocol.AddExtendedAdvertisingParameters(_controller, (byte)instance, flags | MgmtProtocol.FlagParamIntervals, units, units, 127, KernelTimeoutSeconds),
                MgmtProtocol.OpAddExtAdvParams));
            Check(_channel.Execute(MgmtProtocol.AddExtendedAdvertisingData(_controller, (byte)instance, adData), MgmtProtocol.OpAddExtAdvData));
        }
        else
        {
            // one command carries data and timeout and resets the lifetime
            Check(_channel.Execute(MgmtProtocol.AddAdvertising(_controller, (byte)instance, flags, adData, KernelTimeoutSeconds), MgmtProtocol.OpAddAdvertising));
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
    /// has also untracked it, so nothing is re-created after a stop. A refresh takes the same connectable / non-connectable path as
    /// an update (<see cref="SendAdaptive"/>), which also re-starts an instance that stopped advertising because a central connected.
    /// A refresh that still fails is only retried at the next tick; the kernel timeout leaves room for two missed ticks.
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
                    SendAdaptive(instance, tracked.AdData, tracked.Interval);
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
/// Management channel over the kernel control socket.
/// </summary>
/// <remarks>
/// The kernel queues every management event of every program on the machine (device found, discovering, settings, ...) on
/// each control socket. When nobody reads them the receive buffer fills up and the kernel can no longer queue the reply of a
/// command: <c>write</c> then fails with ENOMEM although the command may have been executed. Therefore the channel drains the
/// socket before every command, retries a command that hit ENOMEM, and drains in the background while the app is idle.
/// </remarks>
public sealed class MgmtSocketChannel : IMgmtChannel
{
    /// <summary>
    /// Total time one command may take for its reply (the kernel answers within 3 s at the latest).
    /// </summary>
    public static readonly TimeSpan DefaultReplyTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How often the idle drain looks at the socket (the buffer holds some hundred events, this is far below that).
    /// </summary>
    public static readonly TimeSpan DefaultDrainInterval = TimeSpan.FromMilliseconds(500);

    private const int NoMemory = 12; // ENOMEM
    private const int WriteAttempts = 4;

    private readonly IMgmtSocketApi _api;
    private readonly TimeSpan _replyTimeout;
    private readonly object _lock = new();
    private readonly byte[] _buffer = new byte[1024];
    private readonly ManualResetEventSlim _stop = new(false);
    private readonly Thread? _drainThread;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ushort, bool> _discovering = new();
    private bool _disposed;

    /// <summary>
    /// Creates the channel over a socket API.
    /// </summary>
    /// <param name="api">The socket calls (the real libc ones, or a fake in tests).</param>
    /// <param name="replyTimeout">Total time limit per command, default <see cref="DefaultReplyTimeout"/>.</param>
    /// <param name="drainInterval">Interval of the idle drain; null starts no drain thread (tests call <see cref="DrainOnce"/>).</param>
    public MgmtSocketChannel(IMgmtSocketApi api, TimeSpan? replyTimeout = null, TimeSpan? drainInterval = null)
    {
        _api = api;
        _replyTimeout = replyTimeout ?? DefaultReplyTimeout;
        if (drainInterval is { } interval)
        {
            _drainThread = new Thread(() => DrainLoop(interval)) { IsBackground = true, Name = "bc2-mgmt-drain" };
            _drainThread.Start();
        }
    }

    /// <summary>
    /// Opens the control channel; null when the kernel has no Bluetooth socket support or the process lacks CAP_NET_ADMIN.
    /// </summary>
    public static MgmtSocketChannel? TryOpen()
        => LibcMgmtSocketApi.TryOpen() is { } api ? new MgmtSocketChannel(api, drainInterval: DefaultDrainInterval) : null;

    /// <inheritdoc />
    public bool IsDiscovering(ushort controller) => _discovering.TryGetValue(controller, out var discovering) && discovering;

    /// <summary>
    /// Throws away everything that is queued on the socket without waiting.
    /// </summary>
    /// <returns>The number of discarded packets.</returns>
    public int DrainOnce()
    {
        lock (_lock)
        {
            return DrainLocked();
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Every queued packet is discarded first, so neither a stale event nor the late reply of an earlier command (same
    /// opcode) can be taken for the reply of this one. When <c>write</c> fails with ENOMEM the buffer is drained and the
    /// command is sent again. The kernel may already have executed the command in that case (only its reply could not be
    /// queued): repeating is harmless for Add Advertising, Add Extended Advertising Parameters/Data (they replace the instance)
    /// and the read commands; repeating Remove Advertising answers "Invalid Parameters" the second time, which both callers
    /// treat as "instance is gone" (<see cref="MgmtAdvertisingTransport.RemoveIfPresent"/> then reports false although it
    /// was present - an accepted inaccuracy, the instance is removed in any case).
    /// </remarks>
    public MgmtReply Execute(byte[] packet, ushort opcode)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var deadline = Environment.TickCount64 + (long)_replyTimeout.TotalMilliseconds;
            Write(packet);
            return WaitForReply(opcode, deadline);
        }
    }

    /// <summary>
    /// Drains the socket and writes the packet, repeating after ENOMEM (caller holds the lock).
    /// </summary>
    private void Write(byte[] packet)
    {
        for (var attempt = 1; ; attempt++)
        {
            DrainLocked();
            var result = _api.Write(packet);
            if (result >= 0)
            {
                return;
            }

            if (result != -NoMemory || attempt >= WriteAttempts)
            {
                throw new InvalidOperationException("Writing to the management socket failed: errno " + -result);
            }
        }
    }

    /// <summary>
    /// Reads until the reply of the opcode arrives or the deadline passes (caller holds the lock).
    /// </summary>
    private MgmtReply WaitForReply(ushort opcode, long deadline)
    {
        while (true)
        {
            var remaining = TimeSpan.FromMilliseconds(Math.Max(0, deadline - Environment.TickCount64));
            var count = _api.Receive(_buffer, remaining);
            if (count < 0)
            {
                throw new InvalidOperationException("Reading from the management socket failed: errno " + -count);
            }

            // other events (index added, new settings, ...) arrive on the same socket: skip them (the scan state is noted)
            if (count > 0)
            {
                NoteEvent(count);
            }

            if (count > 0 && MgmtProtocol.ParseReply(_buffer.AsSpan(0, count)) is { } reply && reply.Opcode == opcode)
            {
                return reply;
            }

            if (count == 0 || Environment.TickCount64 >= deadline)
            {
                throw new TimeoutException("No reply from the management socket.");
            }
        }
    }

    /// <summary>
    /// Discards all queued packets (caller holds the lock). Read errors end the drain; the next command reports them.
    /// </summary>
    private int DrainLocked()
    {
        var discarded = 0;
        int count;
        while ((count = _api.Receive(_buffer, TimeSpan.Zero)) > 0)
        {
            discarded++;
            NoteEvent(count);
        }

        return discarded;
    }

    /// <summary>
    /// Remembers the scan state of a Discovering event that is in the buffer (caller holds the lock).
    /// </summary>
    private void NoteEvent(int count)
    {
        if (MgmtProtocol.ParseDiscovering(_buffer.AsSpan(0, count)) is { } state)
        {
            _discovering[state.Controller] = state.Discovering;
        }
    }

    /// <summary>
    /// Empties the receive buffer at a low rate so that it cannot fill up while no command runs.
    /// </summary>
    private void DrainLoop(TimeSpan interval)
    {
        while (!_stop.Wait(interval))
        {
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                DrainLocked();
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _stop.Set();
        _drainThread?.Join(); // the loop takes the lock only briefly, so this ends at once
        _api.Dispose();
        _stop.Dispose();
    }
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
