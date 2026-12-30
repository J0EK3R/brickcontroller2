// Bounded queue between the producers (property handlers, the log provider) and the single sender task.
using System;
using System.Threading;
using System.Threading.Channels;

namespace BrickController2.Mqtt.Connection;

/// <summary>
/// What producers see of the client: a non-blocking way to queue messages and the connection state.
/// </summary>
public interface IMqttOutbox
{
    /// <summary>
    /// Whether the client is connected to the broker right now.
    /// </summary>
    bool IsConnected { get; }

    /// <summary>
    /// Queues a message; never blocks and never touches the network. Ignored while the client is not running.
    /// </summary>
    /// <param name="message">The message.</param>
    void Enqueue(MqttOutgoing message);
}

/// <summary>
/// Bounded FIFO (capacity 1000, oldest entries are dropped when full) drained by one sender task.
/// While the client is stopped nothing is queued.
/// </summary>
public sealed class OutgoingQueue : IMqttOutbox
{
    /// <summary>
    /// Maximum number of waiting messages.
    /// </summary>
    public const int Capacity = 1000;

    private readonly Channel<MqttOutgoing> _channel;
    private long _dropped;
    private volatile bool _active;
    private volatile bool _connected;

    /// <summary>
    /// Creates the queue.
    /// </summary>
    public OutgoingQueue()
    {
        _channel = Channel.CreateBounded<MqttOutgoing>(
            new BoundedChannelOptions(Capacity) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true },
            _ => Interlocked.Increment(ref _dropped));
    }

    /// <inheritdoc />
    public bool IsConnected => _connected;

    /// <summary>
    /// The reading side for the sender task.
    /// </summary>
    public ChannelReader<MqttOutgoing> Reader => _channel.Reader;

    /// <summary>
    /// Whether messages are accepted (a client session is running).
    /// </summary>
    public bool IsActive => _active;

    /// <inheritdoc />
    public void Enqueue(MqttOutgoing message)
    {
        if (_active)
        {
            _channel.Writer.TryWrite(message);
        }
    }

    /// <summary>
    /// Starts or ends a session; ending also empties the queue.
    /// </summary>
    /// <param name="active">Whether messages are accepted.</param>
    public void SetActive(bool active)
    {
        _active = active;
        if (!active)
        {
            _connected = false;
            Clear();
        }
    }

    /// <summary>
    /// Records whether a broker connection exists (read by the log pipeline).
    /// </summary>
    /// <param name="connected">The connection state.</param>
    public void SetConnected(bool connected) => _connected = connected;

    /// <summary>
    /// Removes all waiting messages (snapshots are regenerated on every connect).
    /// </summary>
    public void Clear()
    {
        while (_channel.Reader.TryRead(out _))
        {
            // discard
        }
    }

    /// <summary>
    /// Returns the number of messages dropped because the queue was full since the last call.
    /// </summary>
    public long TakeDropped() => Interlocked.Exchange(ref _dropped, 0);
}
