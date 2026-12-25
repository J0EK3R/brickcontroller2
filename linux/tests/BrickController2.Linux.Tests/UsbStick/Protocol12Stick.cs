// Protocol12Stick: a wrapper around the shared fake stick that additionally speaks protocol 1.2 (GET_STATS, GET_TUNING, SET_TUNING).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.PlatformServices.BluetoothLE.UsbStick;

namespace BrickController2.Linux.Tests.UsbStick;

/// <summary>
/// Locator that hands out <see cref="Protocol12Transport"/>s around the transports of an inner (fake) locator. The shared fake
/// firmware of the usb-stick block only knows protocol 1.1, and that block must not change, so the 1.2 behaviour lives here.
/// </summary>
internal sealed class Protocol12Locator : IStickLocator
{
    private readonly IStickLocator _inner;

    /// <summary>
    /// Creates the locator.
    /// </summary>
    /// <param name="inner">The fake locator.</param>
    public Protocol12Locator(IStickLocator inner)
    {
        _inner = inner;
    }

    /// <summary>
    /// The state of the 1.2 firmware (shared by every transport created).
    /// </summary>
    public Protocol12State State { get; } = new();

    /// <inheritdoc />
    public IReadOnlyList<string> ListCandidatePortNames() => _inner.ListCandidatePortNames();

    /// <inheritdoc />
    public IEnumerable<IStickTransport> EnumerateCandidates() => _inner.EnumerateCandidates().Select(t => new Protocol12Transport(t, State));
}

/// <summary>
/// What the fake 1.2 firmware keeps and what the host asked.
/// </summary>
internal sealed class Protocol12State
{
    /// <summary>
    /// Tuning values by key (defaults like the firmware).
    /// </summary>
    public Dictionary<byte, int> Tuning { get; } = new() { [1] = 7, [2] = 0, [3] = 0 };

    /// <summary>
    /// The reset flag of every GET_STATS received.
    /// </summary>
    public List<bool> StatsResets { get; } = new();
}

/// <summary>
/// Transport that answers the protocol 1.2 requests itself, announces protocol 1.2 in HELLO_RSP and passes everything else on.
/// </summary>
internal sealed class Protocol12Transport : IStickTransport
{
    private readonly IStickTransport _inner;
    private readonly Protocol12State _state;
    private readonly StickFrameParser _fromStick = new(TimeProvider.System);
    private readonly StickFrameParser _fromHost = new(TimeProvider.System);

    /// <summary>
    /// Creates the wrapper.
    /// </summary>
    /// <param name="inner">The transport of the fake stick.</param>
    /// <param name="state">The firmware state.</param>
    public Protocol12Transport(IStickTransport inner, Protocol12State state)
    {
        _inner = inner;
        _state = state;
        inner.DataReceived += OnInnerData;
        inner.Disconnected += () => Disconnected?.Invoke();
    }

    /// <inheritdoc />
    public event Action<byte[]>? DataReceived;

    /// <inheritdoc />
    public event Action? Disconnected;

    /// <inheritdoc />
    public string Name => _inner.Name;

    /// <inheritdoc />
    public void Open() => _inner.Open();

    /// <inheritdoc />
    public void Close() => _inner.Close();

    /// <inheritdoc />
    public void Dispose() => _inner.Dispose();

    /// <inheritdoc />
    public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        // the frames are parsed only to find the 1.2 requests; every other frame goes to the fake unchanged
        var own = _fromHost.Feed(data.Span).Where(f => f.Type is 0x20 or 0x21 or 0x22).ToList();
        if (own.Count == 0)
        {
            return _inner.WriteAsync(data, cancellationToken);
        }

        foreach (var frame in own)
        {
            DataReceived?.Invoke(Answer(frame));
        }

        return Task.CompletedTask;
    }

    // Re-encodes the frames of the stick; HELLO_RSP gets protocol minor 2.
    private void OnInnerData(byte[] data)
    {
        foreach (var frame in _fromStick.Feed(data))
        {
            var payload = frame.Payload.ToArray();
            if (frame.Type == 0x81 && payload.Length > 8)
            {
                payload[8] = 2;
            }

            DataReceived?.Invoke(StickFrameEncoder.Encode(frame.Type, frame.Seq, payload));
        }
    }

    private byte[] Answer(StickFrame request)
    {
        if (request.Type == 0x20)
        {
            _state.StatsResets.Add(request.Payload[0] == 1);
            var payload = new byte[40];
            uint[] values = [120000, 5000, 2, 3, 4800, 1, 610, 1210, 2928000, 7];
            for (var i = 0; i < values.Length; i++)
            {
                BitConverter.TryWriteBytes(payload.AsSpan(i * 4), values[i]);
            }

            return StickFrameEncoder.Encode(0xA2, request.Seq, payload);
        }

        var key = request.Payload[0];
        if (!_state.Tuning.ContainsKey(key))
        {
            return StickFrameEncoder.Encode(0x80, request.Seq, [request.Type, 3]); // BAD_PARAM
        }

        if (request.Type == 0x22)
        {
            _state.Tuning[key] = BitConverter.ToInt32(request.Payload, 1);
        }

        var extra = new byte[7];
        extra[0] = request.Type;
        extra[2] = key;
        BitConverter.TryWriteBytes(extra.AsSpan(3), _state.Tuning[key]);
        return StickFrameEncoder.Encode(0x80, request.Seq, extra);
    }
}
