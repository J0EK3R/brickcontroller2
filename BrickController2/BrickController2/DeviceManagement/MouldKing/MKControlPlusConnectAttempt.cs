// State of ONE connection attempt of a Control Plus hub (MKH4.0, MKH6.0).
//
// BluetoothDevice reports a lost link only after the connect setup has finished (its disconnect handler waits for
// the lock that ConnectAsync holds during the whole setup). To notice the loss at once, the hub watches the
// disconnect callback of the platform itself (see MKControlPlusGuardedBleService) and records it in the attempt object.
// The attempt also decides which late callbacks may still reach BluetoothDevice: a callback of an attempt that was
// given up must never tear down the next attempt.

using System;
using System.Threading;

namespace BrickController2.DeviceManagement.MouldKing;

/// <summary>
/// One connection attempt. It starts in the setup phase, becomes established when the hub answered and the setup
/// is complete, or is retired when the attempt failed. The cancellation token of the attempt is cancelled as soon
/// as the link is lost during the setup.
/// </summary>
internal sealed class MKControlPlusConnectAttempt : IDisposable
{
    /// <summary>
    /// Phases of an attempt. Transitions only go forward: Setup -> Established or Setup -> Retired,
    /// Established -> Retired.
    /// </summary>
    private enum Phase
    {
        /// <summary>
        /// The connect setup is running; a link loss is recorded and cancels the setup.
        /// </summary>
        Setup,

        /// <summary>
        /// The setup finished successfully; a link loss is a regular disconnect that is forwarded.
        /// </summary>
        Established,

        /// <summary>
        /// The attempt was given up; none of its late callbacks is forwarded.
        /// </summary>
        Retired,
    }

    /// <summary>
    /// Guards <see cref="_phase"/> and <see cref="_linkLost"/>, which are written by the connect task and by the
    /// platform callback thread. Never held while cancelling (see <see cref="CancelWithoutBlocking"/>).
    /// </summary>
    private readonly object _lock = new();

    /// <summary>
    /// Token source linked to the caller token (and the optional deadline). Cancelled when the link is lost.
    /// </summary>
    private readonly CancellationTokenSource _linked;

    /// <summary>
    /// Optional deadline of the attempt, null for an attempt without a time limit.
    /// </summary>
    private readonly CancellationTokenSource? _deadline;

    /// <summary>
    /// Current phase of the attempt. Guarded by <see cref="_lock"/>.
    /// </summary>
    private Phase _phase = Phase.Setup;

    /// <summary>
    /// True if the link was lost while the attempt was in the setup phase. Guarded by <see cref="_lock"/>.
    /// </summary>
    private bool _linkLost;

    /// <summary>
    /// Time source that measures how long the platform connect call took.
    /// </summary>
    private readonly TimeProvider _time;

    /// <summary>
    /// Timestamp of the start of the platform connect call, null while it has not started.
    /// Guarded by <see cref="_lock"/>.
    /// </summary>
    private long? _connectStartedAt;

    /// <summary>
    /// How long the platform connect call took if it ended without services and was not cancelled, otherwise null.
    /// Guarded by <see cref="_lock"/>.
    /// </summary>
    private TimeSpan? _failedConnectDuration;

    /// <summary>
    /// Creates an attempt.
    /// </summary>
    /// <param name="callerToken">Token of the caller (user, page, MCP request).</param>
    /// <param name="deadline">Time limit of the attempt or null for none.</param>
    /// <param name="time">Time source of the deadline.</param>
    public MKControlPlusConnectAttempt(CancellationToken callerToken, TimeSpan? deadline, TimeProvider time)
    {
        _time = time;
        if (deadline is { } limit)
        {
            _deadline = new CancellationTokenSource(limit, time);
            _linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken, _deadline.Token);
        }
        else
        {
            _linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        }
    }

    /// <summary>
    /// Token for the connect call: cancelled by the caller, by the deadline or by a link loss during the setup.
    /// </summary>
    public CancellationToken Token => _linked.Token;

    /// <summary>
    /// True if the link was lost while the attempt was in the setup phase.
    /// </summary>
    public bool LinkLost
    {
        get
        {
            lock (_lock)
            {
                return _linkLost;
            }
        }
    }

    /// <summary>
    /// True if the platform connect call ended without services within <paramref name="limit"/> although nobody
    /// cancelled it. That is how a link loss inside the platform connect looks like: the platform swallows the
    /// disconnect callback in that phase (see MKControlPlusGuardedBleDevice), so <see cref="LinkLost"/> stays false.
    /// A device that is not there or a platform timeout takes longer and does not count.
    /// </summary>
    /// <param name="limit">Longest duration of the connect call that still counts as an early failure.</param>
    public bool ConnectFailedWithin(TimeSpan limit)
    {
        lock (_lock)
        {
            return _failedConnectDuration is { } duration && duration < limit;
        }
    }

    /// <summary>
    /// True once the attempt failed and was given up.
    /// </summary>
    public bool IsRetired
    {
        get
        {
            lock (_lock)
            {
                return _phase == Phase.Retired;
            }
        }
    }

    /// <summary>
    /// Notes the start of the platform connect call.
    /// </summary>
    public void MarkConnectStarted()
    {
        lock (_lock)
        {
            _connectStartedAt = _time.GetTimestamp();
        }
    }

    /// <summary>
    /// Notes the end of the platform connect call. Only a call without services that was not cancelled (by the
    /// caller, the deadline or a link loss) is remembered as a failure, together with its duration.
    /// </summary>
    /// <param name="gotServices">True if the platform returned services.</param>
    public void MarkConnectEnded(bool gotServices)
    {
        lock (_lock)
        {
            if (gotServices || _linked.IsCancellationRequested || _connectStartedAt is not { } started)
            {
                return;
            }

            _failedConnectDuration = _time.GetElapsedTime(started);
        }
    }

    /// <summary>
    /// Records that the link is gone. Only counts during the setup: afterwards the platform callback is the
    /// regular way to learn about a loss. Cancels the token, so the setup stops at once.
    /// </summary>
    public void ReportLinkLost()
    {
        lock (_lock)
        {
            if (_phase != Phase.Setup)
            {
                return;
            }

            _linkLost = true;
        }

        CancelWithoutBlocking();
    }

    /// <summary>
    /// Throws if the link was lost during the setup, so a loop that only checks the caller token stops at once
    /// (the cancellation of the token itself is delivered asynchronously).
    /// </summary>
    public void ThrowIfLinkLost()
    {
        if (LinkLost)
        {
            throw new OperationCanceledException("The link was lost during the connect setup.");
        }
    }

    /// <summary>
    /// Handles the disconnect callback of the platform.
    /// During the setup the loss is recorded and swallowed (the failing connect disconnects by itself).
    /// Returns true if the callback belongs to an established connection and has to be forwarded.
    /// A retired attempt never forwards.
    /// </summary>
    /// <returns>True if the disconnect has to be forwarded to the device.</returns>
    public bool OnPlatformDisconnected()
    {
        lock (_lock)
        {
            switch (_phase)
            {
                case Phase.Established:
                    return true;

                case Phase.Setup:
                    _linkLost = true;
                    break;

                default:
                    return false;
            }
        }

        CancelWithoutBlocking();
        return false;
    }

    /// <summary>
    /// Declares the setup as finished successfully. Fails if the link was lost before; after this call a loss
    /// is reported as a regular disconnect of an established connection.
    /// </summary>
    /// <returns>True if the attempt is now established, false if the link was lost or the attempt is not in the setup phase.</returns>
    public bool TryEstablish()
    {
        lock (_lock)
        {
            if (_linkLost || _phase != Phase.Setup)
            {
                return false;
            }

            _phase = Phase.Established;
            return true;
        }
    }

    /// <summary>
    /// Gives the attempt up: none of its late callbacks (disconnect, notifications) is forwarded any more.
    /// </summary>
    public void Retire()
    {
        lock (_lock)
        {
            _phase = Phase.Retired;
        }
    }

    /// <summary>
    /// Releases the token sources. A pending asynchronous cancel tolerates the disposal.
    /// </summary>
    public void Dispose()
    {
        _linked.Dispose();
        _deadline?.Dispose();
    }

    /// <summary>
    /// Cancels on a pool thread. The platform calls the disconnect callback while it holds its own locks, and
    /// the continuations of the cancelled setup must not run inside them.
    /// </summary>
    private void CancelWithoutBlocking()
    {
        ThreadPool.UnsafeQueueUserWorkItem(
            _ =>
            {
                try
                {
                    _linked.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // the attempt is over already
                }
            },
            null);
    }
}
