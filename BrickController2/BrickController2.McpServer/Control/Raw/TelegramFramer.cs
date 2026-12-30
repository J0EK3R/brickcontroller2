// Reassembles the T...W messages a device writes in chunks of at most 20 bytes.
using System;
using System.Collections.Generic;

namespace BrickController2.McpServer.Control.Raw;

/// <summary>
/// State machine over the bytes written to the device: <c>T</c> opens a message, <c>W</c> closes it. A single byte
/// <c>0x01</c> is an acknowledge and ignored, other bytes outside a message are garbage and ignored. The framer tells
/// whether a message is half written (<see cref="IsMidMessage"/>) and remembers the last complete drive message, so
/// <c>get_outputs</c> can show the whole telegram instead of the last chunk or the acknowledge byte.
/// A half written message that is not continued within the stale time counts as abandoned, so a hub that stays
/// half-written never blocks the write gate forever.
/// </summary>
public sealed class TelegramFramer
{
    private const int MaxMessageLength = 128;
    private const byte Start = (byte)'T';
    private const byte End = (byte)'W';
    private const byte Ack = 0x01;

    private readonly object _lock = new();
    private readonly TimeProvider _time;
    private readonly TimeSpan _staleAfter;
    private readonly List<byte> _open = [];
    private long _lastFeed;
    private bool _isOpen;
    private FramedMessage? _lastDrive;
    private FramedMessage? _lastMessage;

    /// <summary>
    /// Creates the framer.
    /// </summary>
    /// <param name="time">Clock for the stale detection and the message timestamps.</param>
    /// <param name="staleAfter">Time after which an unfinished message is abandoned.</param>
    public TelegramFramer(TimeProvider time, TimeSpan staleAfter)
    {
        _time = time;
        _staleAfter = staleAfter;
    }

    /// <summary>
    /// Whether the last chunk left a message open and that was not too long ago.
    /// </summary>
    public bool IsMidMessage
    {
        get
        {
            lock (_lock)
            {
                if (_isOpen && _time.GetElapsedTime(_lastFeed) >= _staleAfter)
                {
                    // Abandoned: the writer never finished it.
                    Discard();
                }

                return _isOpen;
            }
        }
    }

    /// <summary>
    /// The last complete speed (<c>4</c>) or position (<c>3</c>) message, or null.
    /// </summary>
    public FramedMessage? LastDrive
    {
        get { lock (_lock) { return _lastDrive; } }
    }

    /// <summary>
    /// The last complete message of any kind, or null.
    /// </summary>
    public FramedMessage? LastMessage
    {
        get { lock (_lock) { return _lastMessage; } }
    }

    /// <summary>
    /// Feeds one written chunk.
    /// </summary>
    /// <param name="chunk">The bytes of one BLE write.</param>
    public void Feed(ReadOnlySpan<byte> chunk)
    {
        lock (_lock)
        {
            _lastFeed = _time.GetTimestamp();
            foreach (var b in chunk)
            {
                Feed(b);
            }
        }
    }

    // Handles one byte under the lock.
    private void Feed(byte b)
    {
        if (b == Start)
        {
            // A new start always restarts: whatever was open is lost (the hub resynchronises on T as well).
            _open.Clear();
            _open.Add(b);
            _isOpen = true;
            return;
        }

        if (!_isOpen || b == Ack)
        {
            // Acknowledge bytes and garbage between messages (or inside one) are not part of any message.
            return;
        }

        _open.Add(b);
        if (b == End)
        {
            Complete();
        }
        else if (_open.Count > MaxMessageLength)
        {
            Discard();
        }
    }

    // Publishes the finished message.
    private void Complete()
    {
        var bytes = _open.ToArray();
        Discard();
        if (bytes.Length < 5)
        {
            return;
        }

        var message = new FramedMessage(_time.GetUtcNow(), bytes, (char)bytes[3]);
        _lastMessage = message;
        if (message.Command is '4' or '3')
        {
            _lastDrive = message;
        }
    }

    private void Discard()
    {
        _open.Clear();
        _isOpen = false;
    }

    /// <summary>
    /// Forgets everything (connection ended).
    /// </summary>
    public void Reset()
    {
        lock (_lock)
        {
            Discard();
            _lastDrive = null;
            _lastMessage = null;
        }
    }
}
