// Freshness state machine of one stream: decides what the UI may show (live, dimmed, or nothing).
using System;

namespace BrickController2.CameraView.Streaming;

/// <summary>
/// Freshness of a stream as shown to the user.
/// </summary>
public enum StreamState
{
    /// <summary>
    /// Waiting for the first frame after start.
    /// </summary>
    Connecting,

    /// <summary>
    /// Frames arrive in time.
    /// </summary>
    Live,

    /// <summary>
    /// The newest frame is older than the stale limit: the picture must be shown dimmed with a warning.
    /// </summary>
    Stale,

    /// <summary>
    /// No usable picture: the last frame must not be shown any more.
    /// </summary>
    Lost,
}

/// <summary>
/// Derives the <see cref="StreamState"/> from the time of the last frame, with an injectable clock.
/// A frozen last picture is dangerous when driving, so the state degrades with the frame age even when no
/// event happens: Live up to 700 ms, Stale up to 3 s, then Lost.
/// Only a frame that was decoded (and handed to the surfaces) counts, never one that merely arrived, and only if it
/// belongs to the current connection: every connection start, failure and session start opens a new generation, so
/// a frame that is still on its way through the decoder can never make an old picture look live.
/// </summary>
public sealed class StreamHealth
{
    private readonly object _lock = new();
    private readonly TimeProvider _time;
    private long _generation;
    private long _startTimestamp;
    private long _lastFrameTimestamp;
    private bool _hasFrame;
    private bool _failed;

    /// <summary>
    /// Creates the state machine in the Connecting state.
    /// </summary>
    public StreamHealth(TimeProvider time)
    {
        _time = time;
        _startTimestamp = time.GetTimestamp();
    }

    /// <summary>
    /// Age at which a picture counts as stale.
    /// </summary>
    public static TimeSpan StaleAfter { get; } = TimeSpan.FromMilliseconds(700);

    /// <summary>
    /// Age at which the picture is given up.
    /// </summary>
    public static TimeSpan LostAfter { get; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Number of the current connection; frames carry the number of the connection they came from.
    /// </summary>
    public long Generation
    {
        get
        {
            lock (_lock)
            {
                return _generation;
            }
        }
    }

    /// <summary>
    /// Begins a new session: no frame yet, no failure, frames of earlier sessions are void.
    /// </summary>
    public void Start()
    {
        lock (_lock)
        {
            _generation++;
            _startTimestamp = _time.GetTimestamp();
            _hasFrame = false;
            _failed = false;
        }
    }

    /// <summary>
    /// A connection attempt begins: frames of earlier connections are void and the old picture no longer counts.
    /// A failure flag of the previous connection stays until a frame of the new one was decoded.
    /// </summary>
    public void OnConnectionStarted()
    {
        lock (_lock)
        {
            _generation++;
            _hasFrame = false;
        }
    }

    /// <summary>
    /// Records a frame that was decoded and handed to the surfaces.
    /// </summary>
    /// <param name="generation">The connection the frame came from.</param>
    /// <returns>False when the frame belongs to an older connection and was ignored.</returns>
    public bool OnFrameDecoded(long generation)
    {
        lock (_lock)
        {
            if (generation != _generation)
            {
                return false;
            }

            _lastFrameTimestamp = _time.GetTimestamp();
            _hasFrame = true;
            _failed = false;
            return true;
        }
    }

    /// <summary>
    /// The connection broke: the stream is lost at once and frames still in flight are void.
    /// </summary>
    public void OnConnectionFailed()
    {
        lock (_lock)
        {
            _generation++;
            _failed = true;
        }
    }

    /// <summary>
    /// Age of the newest decoded frame, null while there is none.
    /// </summary>
    public TimeSpan? FrameAge
    {
        get
        {
            lock (_lock)
            {
                return _hasFrame ? _time.GetElapsedTime(_lastFrameTimestamp) : null;
            }
        }
    }

    /// <summary>
    /// The state right now; degrades with time without any further call.
    /// </summary>
    public StreamState Evaluate()
    {
        lock (_lock)
        {
            if (_failed)
            {
                return StreamState.Lost;
            }

            if (!_hasFrame)
            {
                return _time.GetElapsedTime(_startTimestamp) > LostAfter ? StreamState.Lost : StreamState.Connecting;
            }

            var age = _time.GetElapsedTime(_lastFrameTimestamp);
            if (age <= StaleAfter)
            {
                return StreamState.Live;
            }

            return age <= LostAfter ? StreamState.Stale : StreamState.Lost;
        }
    }
}
