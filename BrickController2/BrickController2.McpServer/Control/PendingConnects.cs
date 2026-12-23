// Bookkeeping of the connect_device calls that are running right now, so that disconnect_device can cancel them.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace BrickController2.McpServer.Control;

/// <summary>
/// Result of <see cref="PendingConnects.CancelAsync"/>.
/// </summary>
public enum PendingCancelResult
{
    /// <summary>
    /// No connect of the device was running.
    /// </summary>
    NothingRunning,

    /// <summary>
    /// A running connect was cancelled and has finished (it cleaned up after itself).
    /// </summary>
    Cancelled,

    /// <summary>
    /// A running connect was cancelled but did not finish within the wait time.
    /// </summary>
    TimedOut,
}

/// <summary>
/// Registry of the running <c>connect_device</c> calls, keyed by device id. A connect registers itself for its whole
/// lifetime (connect, adopt and clean-up); <c>disconnect_device</c> cancels it through the token of the scope and waits
/// until the scope is disposed, i.e. until the connect has cleaned up. Thread-safe.
/// </summary>
public sealed class PendingConnects
{
    private readonly object _lock = new();
    private readonly Dictionary<string, Scope> _running = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Registers a connect of the device. Dispose the scope when the connect call is over (success or failure).
    /// </summary>
    /// <param name="deviceId">Id of the device that is connected.</param>
    /// <param name="token">Cancellation of the request itself; the scope token also fires when the connect is cancelled here.</param>
    public Scope Begin(string deviceId, CancellationToken token)
    {
        var scope = new Scope(this, deviceId, CancellationTokenSource.CreateLinkedTokenSource(token));
        lock (_lock)
        {
            // a second connect of the same device cannot run in parallel (the ownership check refuses it); the newest wins
            _running[deviceId] = scope;
        }

        return scope;
    }

    /// <summary>
    /// Whether a connect_device call of this device is running right now.
    /// </summary>
    /// <param name="deviceId">Device id.</param>
    public bool IsRunning(string deviceId)
    {
        lock (_lock)
        {
            return _running.ContainsKey(deviceId);
        }
    }

    /// <summary>
    /// Cancels the running connect of a device and waits until it has finished.
    /// </summary>
    /// <param name="deviceId">Id of the device.</param>
    /// <param name="timeout">How long to wait for the connect to finish.</param>
    /// <param name="time">Clock for the wait.</param>
    /// <param name="token">Cancellation of the wait.</param>
    public async Task<PendingCancelResult> CancelAsync(string deviceId, TimeSpan timeout, TimeProvider time, CancellationToken token)
    {
        Scope? scope;
        lock (_lock)
        {
            _running.TryGetValue(deviceId, out scope);
        }

        if (scope is null)
        {
            return PendingCancelResult.NothingRunning;
        }

        scope.Cancel();
        try
        {
            await scope.Finished.WaitAsync(timeout, time, token);
            return PendingCancelResult.Cancelled;
        }
        catch (TimeoutException)
        {
            return PendingCancelResult.TimedOut;
        }
    }

    private void End(Scope scope)
    {
        lock (_lock)
        {
            if (_running.TryGetValue(scope.DeviceId, out var current) && ReferenceEquals(current, scope))
            {
                _running.Remove(scope.DeviceId);
            }
        }
    }

    /// <summary>
    /// One running connect. Dispose it when the connect call has finished.
    /// </summary>
    public sealed class Scope : IDisposable
    {
        private readonly PendingConnects _owner;
        private readonly CancellationTokenSource _cts;
        private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Scope(PendingConnects owner, string deviceId, CancellationTokenSource cts)
        {
            _owner = owner;
            DeviceId = deviceId;
            _cts = cts;
        }

        /// <summary>
        /// Id of the device that is connected.
        /// </summary>
        public string DeviceId { get; }

        /// <summary>
        /// Fires when the request is cancelled or when disconnect_device cancels this connect.
        /// </summary>
        public CancellationToken Token => _cts.Token;

        internal Task Finished => _finished.Task;

        internal void Cancel()
        {
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // the connect finished in the meantime: nothing left to cancel
            }
        }

        /// <inheritdoc />
        public void Dispose()
        {
            _owner.End(this);
            _finished.TrySetResult();
            _cts.Dispose();
        }
    }
}
