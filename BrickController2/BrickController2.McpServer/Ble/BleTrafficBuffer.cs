// Bounded buffer of the captured BLE traffic plus the "last telegram per device" bookkeeping.
using System;
using System.Collections.Generic;
using BrickController2.McpServer.Diagnostics;

namespace BrickController2.McpServer.Ble;

/// <summary>
/// Summary of the traffic of one device address.
/// </summary>
/// <param name="LastTx">Last telegram sent to the device, or null.</param>
/// <param name="LastRx">Last telegram received from the device, or null.</param>
/// <param name="TxCount">Number of sent telegrams.</param>
/// <param name="RxCount">Number of received telegrams.</param>
public sealed record BleDeviceTraffic(BleTrafficEntry? LastTx, BleTrafficEntry? LastRx, long TxCount, long RxCount);

/// <summary>
/// Shared buffer of all BLE traffic. Recording copies the payload, never throws and does nothing while capturing is disabled.
/// </summary>
public sealed class BleTrafficBuffer
{
    /// <summary>
    /// Maximum number of payload bytes kept per entry.
    /// </summary>
    public const int MaxDataBytes = 256;

    private readonly McpRuntimeState _state;
    private readonly TimeProvider _time;
    private readonly object _lock = new();
    private readonly Dictionary<string, (BleTrafficEntry? Tx, BleTrafficEntry? Rx, long TxCount, long RxCount)> _perDevice =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Creates the buffer.
    /// </summary>
    /// <param name="state">Runtime state holding the capture switch.</param>
    /// <param name="time">Clock for the entry timestamps.</param>
    /// <param name="capacity">Maximum number of entries.</param>
    public BleTrafficBuffer(McpRuntimeState state, TimeProvider time, int capacity = 4000)
    {
        _state = state;
        _time = time;
        Entries = new RingBuffer<BleTrafficEntry>(capacity);
    }

    /// <summary>
    /// The underlying ring buffer (read access for the tools).
    /// </summary>
    public RingBuffer<BleTrafficEntry> Entries { get; }

    /// <summary>
    /// Whether recording is currently active (callers may skip building entries when false).
    /// </summary>
    public bool IsCapturing => _state.CaptureEnabled;

    /// <summary>
    /// Records one entry.
    /// </summary>
    /// <param name="address">Device address, or null.</param>
    /// <param name="direction">Direction as seen from the app.</param>
    /// <param name="kind">What happened.</param>
    /// <param name="data">Payload (copied; may be null).</param>
    /// <param name="characteristic">GATT characteristic, if any.</param>
    /// <param name="manufacturerId">Manufacturer id of advertised data, if any.</param>
    /// <param name="ok">Whether the operation succeeded.</param>
    /// <param name="error">Exception text if the operation failed.</param>
    /// <param name="detail">Optional extra text.</param>
    public void Record(
        string? address,
        BleDirection direction,
        BleKind kind,
        ReadOnlySpan<byte> data,
        Guid? characteristic = null,
        ushort? manufacturerId = null,
        bool ok = true,
        string? error = null,
        string? detail = null)
    {
        if (!_state.CaptureEnabled)
        {
            return;
        }

        try
        {
            // Copy now: the caller may reuse or change its array after the call returns.
            var copy = data.Slice(0, Math.Min(data.Length, MaxDataBytes)).ToArray();
            var entry = new BleTrafficEntry(_time.GetUtcNow(), address, direction, kind, characteristic, manufacturerId, copy, data.Length, ok, error, detail);
            Entries.Append(entry);
            UpdateDeviceSummary(entry);
        }
        catch
        {
            // Capturing must never throw into the BLE path.
        }
    }

    /// <summary>
    /// Returns the traffic summary of a device address, or null when nothing was captured for it.
    /// </summary>
    /// <param name="address">Device address.</param>
    public BleDeviceTraffic? GetDeviceTraffic(string address)
    {
        lock (_lock)
        {
            return _perDevice.TryGetValue(address, out var v) ? new BleDeviceTraffic(v.Tx, v.Rx, v.TxCount, v.RxCount) : null;
        }
    }

    /// <summary>
    /// Forgets all captured entries and per device summaries.
    /// </summary>
    public void Clear()
    {
        Entries.Clear();
        lock (_lock)
        {
            _perDevice.Clear();
        }
    }

    // Only telegrams (not connect/scan bookkeeping) count as "last telegram".
    private void UpdateDeviceSummary(BleTrafficEntry entry)
    {
        if (entry.Address is null || !IsTelegram(entry.Kind))
        {
            return;
        }

        lock (_lock)
        {
            _perDevice.TryGetValue(entry.Address, out var current);
            _perDevice[entry.Address] = entry.Direction == BleDirection.Tx
                ? (entry, current.Rx, current.TxCount + 1, current.RxCount)
                : (current.Tx, entry, current.TxCount, current.RxCount + 1);
        }
    }

    private static bool IsTelegram(BleKind kind) => kind is BleKind.Write or BleKind.WriteNoResponse or BleKind.Read or BleKind.Notify
        or BleKind.Advertise or BleKind.AdvertiseUpdate;
}
