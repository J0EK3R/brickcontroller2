// RetiredGattTracker.cs
//
// Pure decision logic for "retired" native GATT clients. It has no platform types, so it is unit tested
// on every platform; the Android BluetoothLEDevice only performs the native calls that this class asks for.
//
// Background: if a connect is cancelled while the GATT client is still connecting, any native call on the client
// (Disconnect cancels the pending open in the Bluetooth stack, Close unregisters the client) can cut the client
// off from a link that the stack creates a moment later. The link then comes up without an owner, is never
// reported and never disconnected, and every later connect to the peer fails with status 133.
// A "retired" client is therefore left completely alone: no native call is made until the stack has reported
// the result of its connect. Only then it is disconnected (if it got a link) and closed.
//
// Phases of a retired client:
//   AwaitingResult - nothing was called on it; waits for its first callback (bounded)
//   Disconnecting  - the link was reported and its disconnect requested; waits for Disconnected (bounded)
//
// ALL decisions "what to do on cancel / on callback / on timeout" are made here, in one place.

using System;
using System.Collections.Generic;

namespace BrickController2.PlatformServices.BluetoothLE
{
    /// <summary>
    /// The native action the owner of a retired GATT client has to perform.
    /// </summary>
    public enum RetiredGattAction
    {
        /// <summary>
        /// Nothing to do.
        /// </summary>
        None,

        /// <summary>
        /// Request the disconnect of the link (the client stays registered so the stack can report the result).
        /// </summary>
        Disconnect,

        /// <summary>
        /// Release the client for good (refresh, close and dispose).
        /// </summary>
        Close,

        /// <summary>
        /// Request the disconnect and release the client for good right away (a bounded wait ran out).
        /// </summary>
        DisconnectAndClose,
    }

    /// <summary>
    /// The phase of a retired client; a timer belongs to exactly one phase.
    /// </summary>
    public enum RetiredGattPhase
    {
        /// <summary>
        /// The client is left alone and waits for the first result of its connect.
        /// </summary>
        AwaitingResult,

        /// <summary>
        /// The link was reported and its disconnect requested; the client waits for the Disconnected report.
        /// </summary>
        Disconnecting,
    }

    /// <summary>
    /// One step requested by the tracker: the action and the client it applies to.
    /// </summary>
    /// <typeparam name="T">The type of the native client handle.</typeparam>
    /// <param name="Action">The action to perform.</param>
    /// <param name="Handle">The client the action applies to (null for <see cref="RetiredGattAction.None"/>).</param>
    public readonly record struct RetiredGattStep<T>(RetiredGattAction Action, T? Handle)
        where T : class
    {
        /// <summary>
        /// The step that asks for nothing.
        /// </summary>
        public static RetiredGattStep<T> None => new(RetiredGattAction.None, null);
    }

    /// <summary>
    /// Tracks at most one retired GATT client of a device object.
    /// The class is NOT thread safe: the owner calls it under its own lock.
    /// </summary>
    /// <typeparam name="T">The type of the native client handle.</typeparam>
    public sealed class RetiredGattTracker<T>
        where T : class
    {
        private readonly IEqualityComparer<T> _comparer;

        // the retired client that is still registered in the stack (null = none)
        private T? _pending;

        /// <summary>
        /// Initializes a new instance of the <see cref="RetiredGattTracker{T}"/> class.
        /// </summary>
        /// <param name="comparer">
        /// Decides whether two handles denote the same native client
        /// (for Java objects: the same Java instance, not only the same managed wrapper).
        /// Reference equality is used if null.
        /// </param>
        public RetiredGattTracker(IEqualityComparer<T>? comparer = null)
        {
            _comparer = comparer ?? ReferenceEqualityComparer.Instance;
        }

        /// <summary>
        /// Gets a value indicating whether a retired client is waiting for the end of its retirement.
        /// </summary>
        public bool HasPending => _pending is not null;

        /// <summary>
        /// Gets the phase of the pending client (<see cref="RetiredGattPhase.AwaitingResult"/> if none is pending).
        /// </summary>
        public RetiredGattPhase Phase { get; private set; } = RetiredGattPhase.AwaitingResult;

        /// <summary>
        /// Returns true if <paramref name="handle"/> is the retired client. Callbacks of it must never touch the
        /// state machine of the device.
        /// </summary>
        /// <param name="handle">The client that reported something.</param>
        public bool IsRetired(T handle) => _pending is not null && _comparer.Equals(_pending, handle);

        /// <summary>
        /// Cancel of a connect: the client is retired. NO native call is made on it; the caller starts the timer
        /// of <see cref="RetiredGattPhase.AwaitingResult"/>. Returns a step that closes an older retired client
        /// that was still pending (the tracker holds one client only; a device object is normally not reused
        /// while a client is retired, so this is a safety net).
        /// </summary>
        /// <param name="handle">The client whose connect was cancelled.</param>
        public RetiredGattStep<T> Retire(T handle)
        {
            var previous = _pending;

            _pending = handle;
            Phase = RetiredGattPhase.AwaitingResult;

            return previous is null
                ? RetiredGattStep<T>.None
                : new RetiredGattStep<T>(RetiredGattAction.Close, previous);
        }

        /// <summary>
        /// A connection state callback of the retired client arrived.
        /// Connected with success: the client got its link and owns it, so the link is disconnected (once); the
        /// caller starts the timer of <see cref="RetiredGattPhase.Disconnecting"/>. Disconnected, or any report
        /// with a failure status (e.g. 133): the attempt or the link is over, close the client.
        /// </summary>
        /// <param name="handle">The client that reported the state.</param>
        /// <param name="connected">True for Connected, false for Disconnected.</param>
        /// <param name="success">True if the status of the report was success.</param>
        public RetiredGattStep<T> OnCallback(T handle, bool connected, bool success)
        {
            if (!IsRetired(handle))
            {
                // a late callback of a client that is already closed (or of no retired client): ignored
                return RetiredGattStep<T>.None;
            }

            if (!connected || !success)
            {
                return Finish(handle, RetiredGattAction.Close);
            }

            if (Phase == RetiredGattPhase.Disconnecting)
            {
                // the disconnect was requested already; a repeated Connected report changes nothing
                return RetiredGattStep<T>.None;
            }

            Phase = RetiredGattPhase.Disconnecting;
            return new RetiredGattStep<T>(RetiredGattAction.Disconnect, handle);
        }

        /// <summary>
        /// The bounded wait of a phase ran out. Awaiting the result: no result at all, so disconnect and close
        /// (the same race as with an immediate close exists only if the link comes up in exactly this moment).
        /// Disconnecting: the Disconnected report never came, close. A timer of a phase that is over is ignored.
        /// </summary>
        /// <param name="handle">The client that was waited for.</param>
        /// <param name="phase">The phase the timer was started for.</param>
        public RetiredGattStep<T> OnTimeout(T handle, RetiredGattPhase phase)
        {
            if (!IsRetired(handle) || phase != Phase)
            {
                return RetiredGattStep<T>.None;
            }

            return Finish(handle, phase == RetiredGattPhase.AwaitingResult ? RetiredGattAction.DisconnectAndClose : RetiredGattAction.Close);
        }

        /// <summary>
        /// Ends the retirement of the pending client.
        /// </summary>
        private RetiredGattStep<T> Finish(T handle, RetiredGattAction action)
        {
            _pending = null;
            Phase = RetiredGattPhase.AwaitingResult;
            return new RetiredGattStep<T>(action, handle);
        }
    }
}
