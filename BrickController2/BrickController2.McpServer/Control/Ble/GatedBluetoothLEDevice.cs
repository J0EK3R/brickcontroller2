// BLE device wrapper with the write gate, the message framer and the raw write path.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.McpServer.Control.Raw;
using BrickController2.PlatformServices.BluetoothLE;

namespace BrickController2.McpServer.Control.Ble;

/// <summary>
/// Outcome of a raw write.
/// </summary>
public enum RawWriteStatus
{
    /// <summary>
    /// All chunks were written.
    /// </summary>
    Ok,

    /// <summary>
    /// The device stayed in the middle of one of its own messages (or the gate was not free) for too long.
    /// </summary>
    Busy,

    /// <summary>
    /// A chunk could not be written.
    /// </summary>
    WriteFailed,

    /// <summary>
    /// The connection has no write characteristic or no profile.
    /// </summary>
    NoChannel,

    /// <summary>
    /// The caller cancelled.
    /// </summary>
    Cancelled,
}

/// <summary>
/// Result of <see cref="GatedBluetoothLEDevice.WriteRawAsync"/>.
/// </summary>
/// <param name="Status">What happened.</param>
/// <param name="Chunks">Number of chunks written.</param>
/// <param name="Bytes">Number of bytes written.</param>
/// <param name="Error">Failure text, if any.</param>
/// <param name="Partial">True when a message was left half written.</param>
public sealed record RawWriteOutcome(RawWriteStatus Status, int Chunks, int Bytes, string? Error = null, bool Partial = false);

/// <summary>
/// Forwards every call to the wrapped device unchanged (same results, same exceptions) with three additions:
/// <list type="bullet">
/// <item>on connections that MCP owns and that have a raw profile, every write passes the write gate (one inner write at
/// a time) so a raw telegram can never land between two chunks of the device's own message; the gate is only held for the
/// duration of one inner write, waits for it are bounded and fail open (the write is then done without the gate), so the
/// device is never blocked. Connections of the app and devices without a profile are never gated;</item>
/// <item>the bytes written to the profile's characteristic feed the <see cref="TelegramFramer"/> (last complete drive
/// message, half written message), for connections of any owner;</item>
/// <item>the write characteristic is remembered so <c>send_raw</c> can write through this same path.</item>
/// </list>
/// Nothing the wrapper adds may throw into the app's BLE path.
/// </summary>
public sealed class GatedBluetoothLEDevice : IBluetoothLEDevice
{
    // The device's own writes never wait longer than this for the gate (raw sends hold it for a few chunks only).
    private static readonly TimeSpan GateWaitLimit = TimeSpan.FromSeconds(3);

    // Upper bound of the time one raw send keeps the gate.
    private static readonly TimeSpan RawHoldLimit = TimeSpan.FromMilliseconds(1500);

    private static readonly TimeSpan BusyRetryDelay = TimeSpan.FromMilliseconds(2);

    private readonly IBluetoothLEDevice _inner;
    private readonly string _address;
    private readonly IRawProfile? _profile;
    private readonly TimeProvider _time;
    private readonly Action<GatedBluetoothLEDevice> _onEnded;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly bool _gated;
    private volatile IGattCharacteristic? _writeCharacteristic;

    /// <summary>
    /// Creates the wrapper.
    /// </summary>
    /// <param name="inner">The device below (the traffic capture wrapper in the app).</param>
    /// <param name="address">Device address.</param>
    /// <param name="owner">Who started the connect.</param>
    /// <param name="profile">Raw profile of the device type, or null.</param>
    /// <param name="time">Clock for timeouts and the framer.</param>
    /// <param name="onEnded">Called once when the connection ended (disconnect call or remote loss).</param>
    public GatedBluetoothLEDevice(
        IBluetoothLEDevice inner,
        string address,
        ConnectionOwner owner,
        IRawProfile? profile,
        TimeProvider time,
        Action<GatedBluetoothLEDevice> onEnded)
    {
        _inner = inner;
        _address = address;
        Owner = owner;
        _profile = profile;
        _time = time;
        _onEnded = onEnded;
        Framer = profile?.CreateFramer(time);

        // Only MCP-owned connections with a profile can receive raw writes, so only they need the gate.
        _gated = owner == ConnectionOwner.Mcp && profile is not null;
    }

    /// <summary>
    /// Who started the connect.
    /// </summary>
    public ConnectionOwner Owner { get; }

    /// <summary>
    /// The raw profile, or null.
    /// </summary>
    public IRawProfile? Profile => _profile;

    /// <summary>
    /// Reassembler of the device's own messages, or null without a profile.
    /// </summary>
    public TelegramFramer? Framer { get; }

    /// <summary>
    /// Whether raw writes are possible (MCP-owned connection, profile known and write characteristic discovered).
    /// </summary>
    public bool CanWriteRaw => _gated && _writeCharacteristic is not null;

    /// <inheritdoc />
    public BluetoothLEDeviceState State => _inner.State;

    /// <inheritdoc />
    public async Task<IEnumerable<IGattService>?> ConnectAndDiscoverServicesAsync(
        bool autoConnect,
        Action<Guid, byte[]?> onCharacteristicChanged,
        Action<IBluetoothLEDevice> onDeviceDisconnected,
        CancellationToken token)
    {
        void DeviceDisconnected(IBluetoothLEDevice device)
        {
            NotifyEnded();
            onDeviceDisconnected(device);
        }

        var services = await _inner.ConnectAndDiscoverServicesAsync(autoConnect, onCharacteristicChanged, DeviceDisconnected, token);
        if (services is null)
        {
            return null;
        }

        // The device receives the materialised list, so a single-pass enumerable is not consumed by the lookup below.
        // Connections that are not gated (app-owned, no profile) get the services back untouched.
        if (!_gated)
        {
            return services;
        }

        try
        {
            var list = services.ToList();
            RememberWriteCharacteristic(list);
            return list;
        }
        catch
        {
            // Enumerating must never break the connect: hand the original over, raw is simply unavailable.
            return services;
        }
    }

    /// <inheritdoc />
    public async Task DisconnectAsync()
    {
        try
        {
            await _inner.DisconnectAsync();
        }
        finally
        {
            NotifyEnded();
        }
    }

    /// <inheritdoc />
    public Task<bool> EnableNotificationAsync(IGattCharacteristic characteristic, CancellationToken token)
        => _inner.EnableNotificationAsync(characteristic, token);

    /// <inheritdoc />
    public Task<bool> DisableNotificationAsync(IGattCharacteristic characteristic, CancellationToken token)
        => _inner.DisableNotificationAsync(characteristic, token);

    /// <inheritdoc />
    public Task<byte[]?> ReadAsync(IGattCharacteristic characteristic, CancellationToken token)
        => _inner.ReadAsync(characteristic, token);

    /// <inheritdoc />
    public Task<bool> WriteAsync(IGattCharacteristic characteristic, byte[] data, CancellationToken token)
        => GatedWriteAsync(characteristic, data, token, _inner.WriteAsync);

    /// <inheritdoc />
    public Task<bool> WriteNoResponseAsync(IGattCharacteristic characteristic, byte[] data, CancellationToken token)
        => GatedWriteAsync(characteristic, data, token, _inner.WriteNoResponseAsync);

    /// <summary>
    /// Writes complete messages to the write characteristic, in chunks of at most the packet size, as one uninterrupted
    /// sequence: a message may only start at a message boundary of the device's own traffic, and the gate is held until
    /// all chunks are written (bounded), so the device's own writes cannot be interleaved.
    /// </summary>
    /// <param name="messages">The validated messages.</param>
    /// <param name="busyTimeout">How long to wait for a message boundary and the gate.</param>
    /// <param name="token">Cancellation.</param>
    /// <param name="packetSize">Bytes per BLE write; null = the packet size of the profile.</param>
    public async Task<RawWriteOutcome> WriteRawAsync(IReadOnlyList<byte[]> messages, TimeSpan busyTimeout, CancellationToken token, int? packetSize = null)
    {
        var characteristic = _writeCharacteristic;
        if (!_gated || characteristic is null || Framer is null)
        {
            return new RawWriteOutcome(RawWriteStatus.NoChannel, 0, 0, "The connection has no raw write path.");
        }

        try
        {
            using var busyLimit = new CancellationTokenSource(busyTimeout, _time);
            using var busyToken = CancellationTokenSource.CreateLinkedTokenSource(busyLimit.Token, token);
            if (!await AcquireAtBoundaryAsync(busyToken.Token))
            {
                return new RawWriteOutcome(RawWriteStatus.Busy, 0, 0, "The device is in the middle of one of its own messages.");
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new RawWriteOutcome(RawWriteStatus.Busy, 0, 0, "The device stayed busy for too long.");
        }
        catch (OperationCanceledException)
        {
            return new RawWriteOutcome(RawWriteStatus.Cancelled, 0, 0);
        }

        // The gate is ours now; keep it for all chunks but never longer than the hold limit.
        try
        {
            using var holdLimit = new CancellationTokenSource(RawHoldLimit, _time);
            using var holdToken = CancellationTokenSource.CreateLinkedTokenSource(holdLimit.Token, token);
            return await WriteChunksAsync(messages, characteristic, packetSize ?? _profile!.PacketSize, holdToken.Token);
        }
        finally
        {
            _gate.Release();
        }
    }

    // Takes the gate when no message of the device is open; otherwise retries until the busy token fires.
    private async Task<bool> AcquireAtBoundaryAsync(CancellationToken busyToken)
    {
        while (true)
        {
            await _gate.WaitAsync(busyToken);
            if (!Framer!.IsMidMessage)
            {
                return true;
            }

            // The device is between two chunks of its own message: let it finish.
            _gate.Release();
            await Task.Delay(BusyRetryDelay, _time, busyToken);
        }
    }

    // Writes the chunks with one retry per chunk; the gate is held by the caller.
    private async Task<RawWriteOutcome> WriteChunksAsync(IReadOnlyList<byte[]> messages, IGattCharacteristic characteristic, int packetSize, CancellationToken token)
    {
        var chunks = 0;
        var bytes = 0;
        foreach (var message in messages)
        {
            for (var offset = 0; offset < message.Length; offset += packetSize)
            {
                var chunk = message[offset..Math.Min(message.Length, offset + packetSize)];
                var error = await TryWriteChunkAsync(characteristic, chunk, token);
                if (error is not null)
                {
                    var partial = offset > 0 || chunk.Length < message.Length;
                    return new RawWriteOutcome(token.IsCancellationRequested ? RawWriteStatus.Cancelled : RawWriteStatus.WriteFailed, chunks, bytes, $"Chunk {chunks}: {error}", partial);
                }

                chunks++;
                bytes += chunk.Length;
                SafeFeed(chunk);
            }
        }

        return new RawWriteOutcome(RawWriteStatus.Ok, chunks, bytes);
    }

    // One chunk, retried once; returns the error text or null.
    private async Task<string?> TryWriteChunkAsync(IGattCharacteristic characteristic, byte[] chunk, CancellationToken token)
    {
        string? error = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                if (await _inner.WriteNoResponseAsync(characteristic, chunk, token))
                {
                    return null;
                }

                error = "the device reported a failed write";
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                error = ex.Message;
            }
            catch (OperationCanceledException)
            {
                return "cancelled";
            }
        }

        return error;
    }

    // The device's own write: gated, forwarded unchanged, framer fed afterwards.
    private async Task<bool> GatedWriteAsync(
        IGattCharacteristic characteristic,
        byte[] data,
        CancellationToken token,
        Func<IGattCharacteristic, byte[], CancellationToken, Task<bool>> write)
    {
        // Connections of the app and devices without profile: plain pass-through (the framer is still fed).
        var acquired = _gated && await TryAcquireGateAsync(token);
        try
        {
            // The caller may reuse its buffer once the write started: the framer is fed from a copy taken before.
            var sent = SnapshotForFraming(characteristic, data);
            var ok = await write(characteristic, data, token);
            if (ok && sent is not null)
            {
                SafeFeed(sent);
            }

            return ok;
        }
        finally
        {
            if (acquired)
            {
                _gate.Release();
            }
        }
    }

    // Waits for the gate; on timeout or cancellation the caller writes without it (fail open, the inner write then
    // behaves exactly as without the wrapper, including its own cancellation handling).
    private async Task<bool> TryAcquireGateAsync(CancellationToken token)
    {
        try
        {
            using var limit = new CancellationTokenSource(GateWaitLimit, _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, token);
            await _gate.WaitAsync(linked.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    // Copy of the bytes for the framer; null when the write does not target the profile's characteristic.
    // A missing characteristic (a failed connect leaves the device without one, the inner device then returns false)
    // or missing data is tolerated without throwing: the write is still forwarded unchanged by the caller.
    private byte[]? SnapshotForFraming(IGattCharacteristic? characteristic, byte[]? data)
    {
        if (characteristic is null || data is null || _profile is null || Framer is null)
        {
            return null;
        }

        try
        {
            return characteristic.Uuid == _profile.WriteCharacteristic ? (byte[])data.Clone() : null;
        }
        catch
        {
            return null;
        }
    }

    // Feeds the framer with bytes written to the profile's characteristic; must never break a write.
    private void SafeFeed(byte[] sent)
    {
        try
        {
            Framer?.Feed(sent);
        }
        catch
        {
            // ignored on purpose
        }
    }

    // Remembers the write characteristic of the profile; a failing service enumeration is ignored.
    private void RememberWriteCharacteristic(List<IGattService> services)
    {
        if (_profile is null)
        {
            return;
        }

        try
        {
            _writeCharacteristic = services
                .SelectMany(s => s.Characteristics)
                .FirstOrDefault(c => c.Uuid == _profile.WriteCharacteristic);
        }
        catch
        {
            _writeCharacteristic = null;
        }
    }

    // Tells the registry the connection is over (once, never throwing).
    private void NotifyEnded()
    {
        try
        {
            Framer?.Reset();
            _writeCharacteristic = null;
            _onEnded(this);
        }
        catch
        {
            // ignored on purpose
        }
    }
}
