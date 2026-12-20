using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;

namespace BrickController2.DeviceManagement.IO;

public class OutputValuesGroup<TValue> where TValue : struct, IEquatable<TValue>, INumber<TValue>
{
    private const int MAX_SEND_ATTEMPTS = 5;

    private readonly TValue[] _outputValues; // current snapshot of values, not yet applied
    private readonly TValue[] _commitedOutputValues; // values applied
    private readonly TValue[] _values; // working copy of values, valid until commited

    private readonly Lock _outputLock = new();
    private readonly bool _resendUntilCommitted;

    private int _sendAttemptsLeft;
    private bool _hasCommitted;

    /// <summary>
    /// Create a group of output values.
    /// </summary>
    /// <param name="channelCount">Number of channels</param>
    /// <param name="resendUntilCommitted">
    /// false (default): the values are reported a limited number of times after each change, even if they are never committed.
    /// true: the values are reported until they have been committed (successfully sent), however often that takes.
    /// This is meant for devices that call <see cref="Commit"/> only after a successful write.
    /// </param>
    public OutputValuesGroup(int channelCount, bool resendUntilCommitted = false)
    {
        _resendUntilCommitted = resendUntilCommitted;
        _outputValues = new TValue[channelCount];
        _commitedOutputValues = new TValue[channelCount];
        _values = new TValue[channelCount];
    }

    public bool SetOutput(int channel, TValue value)
    {
        lock (_outputLock)
        {
            if (!_outputValues[channel].Equals(value))
            {
                _outputValues[channel] = value;
                _sendAttemptsLeft = MAX_SEND_ATTEMPTS;

                return true;
            }
        }
        return false;
    }

    public void Initialize() => Reset(MAX_SEND_ATTEMPTS, false);

    public void Clear() => Reset(0, true);

    /// <summary>
    /// Try to get the output values to be sent, if there was any change or last application was not successful
    /// </summary>
    /// <param name="values">Set of all values</param>
    /// <returns>true there is any reason to apply values</returns>
    public bool TryGetValues(out ReadOnlySpan<TValue> values) => TryGetValues(out values, out _);

    /// <summary>
    /// Try to get the output values to be sent, if there was any change or last application was not successful
    /// </summary>
    /// <param name="changes">Collection of changes</param>
    /// <returns>true there is any reason to apply changes</returns>
    public bool TryGetChanges(out IReadOnlyList<KeyValuePair<int, TValue>> changes)
    {
        if (!TryGetValues(out var values, out bool hasCommitted) || values.IsEmpty)
        {
            changes = [];
            return false;
        }

        int changeCount = 0;
        bool isHomogenous = true;
        TValue firstValue = _values[0];
        var buffer = new KeyValuePair<int, TValue>[values.Length];

        for (int i = 0; i < _values.Length; i++)
        {
            TValue value = _values[i];

            if (isHomogenous && !value.Equals(firstValue))
            {
                isHomogenous = false;
            }

            if (!hasCommitted || !value.Equals(_commitedOutputValues[i]))
            {
                buffer[changeCount++] = new KeyValuePair<int, TValue>(i, value);
            }
        }

        if (changeCount == 0)
        {
            changes = [];
            return false;
        }

        if (isHomogenous && changeCount == _values.Length)
        {
            buffer[0] = new KeyValuePair<int, TValue>(int.MaxValue, firstValue);
            changes = new ArraySegment<KeyValuePair<int, TValue>>(buffer, 0, 1);
            return true;
        }

        changes = new ArraySegment<KeyValuePair<int, TValue>>(buffer, 0, changeCount);
        return true;
    }

    /// <summary>
    /// Takes the newest requested values for a send that is already pending (for example held back or failed before),
    /// WITHOUT using up one of the send attempts. <see cref="TryGetValues(out ReadOnlySpan{TValue})"/> hands out a
    /// changed value only a few times and does not hand out values that equal the committed ones, so a pending
    /// send would otherwise keep a stale value while newer ones (for example a stop) are not handed out any more.
    /// A following <see cref="Commit"/> commits the returned values.
    /// </summary>
    /// <param name="values">The newest requested values.</param>
    /// <returns>true if they differ from the committed values (or nothing was committed yet), so they have to be sent;
    /// false if the committed values are already the newest, so nothing is left to send</returns>
    public bool TryRefreshValues(out ReadOnlySpan<TValue> values)
    {
        bool hasCommitted;
        lock (_outputLock)
        {
            _outputValues.CopyTo(_values.AsSpan());
            hasCommitted = _hasCommitted;
        }

        values = _values;
        return !hasCommitted || !values.SequenceEqual(_commitedOutputValues);
    }

    /// <summary>
    /// Confirm that the values have been sent and applied.
    /// </summary>
    public void Commit()
    {
        // reset attempts due to success
        lock (_outputLock)
        {
            // store as last applied values
            _values.CopyTo(_commitedOutputValues.AsSpan());
            _hasCommitted = true;

            // do it conditionally
            if (_sendAttemptsLeft != MAX_SEND_ATTEMPTS)
            {
                _sendAttemptsLeft = 0;
            }
        }
    }

    /// <summary>
    /// Copy the last committed (successfully sent and applied) values.
    /// All values are zero until the first <see cref="Commit"/> and again after <see cref="Initialize"/> or <see cref="Clear"/>.
    /// </summary>
    /// <param name="destination">Span receiving the values, must have at least as many elements as there are channels</param>
    /// <exception cref="ArgumentException">The destination is too short</exception>
    public void CopyCommittedValues(Span<TValue> destination)
    {
        if (destination.Length < _commitedOutputValues.Length)
        {
            throw new ArgumentException("Destination is too short", nameof(destination));
        }

        // copy under lock so a concurrent Commit/Reset cannot produce a torn snapshot
        lock (_outputLock)
        {
            _commitedOutputValues.CopyTo(destination);
        }
    }

    private bool TryGetValues(out ReadOnlySpan<TValue> values, out bool hasCommitted)
    {
        bool sendAttemptsLeft;
        lock (_outputLock)
        {
            _outputValues.CopyTo(_values.AsSpan());
            sendAttemptsLeft = _sendAttemptsLeft > 0;
            _sendAttemptsLeft = sendAttemptsLeft ? --_sendAttemptsLeft : 0;

            // Snapshot _hasCommitted inside the lock to ensure memory barrier visibility
            hasCommitted = _hasCommitted;
        }

        values = _values;
        return (sendAttemptsLeft || _resendUntilCommitted) && (!hasCommitted || !values.SequenceEqual(_commitedOutputValues));
    }

    private void Reset(int attemptsLeft, bool hasCommitted)
    {
        lock (_outputLock)
        {
            // reset all values
            _outputValues.AsSpan().Clear();
            _commitedOutputValues.AsSpan().Clear();
            _values.AsSpan().Clear();
            _sendAttemptsLeft = attemptsLeft;
            _hasCommitted = hasCommitted;
        }
    }
}
