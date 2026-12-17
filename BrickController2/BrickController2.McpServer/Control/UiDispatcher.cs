// Hop to the UI thread with a bounded wait for the hand-over.
using System;
using System.Threading;
using System.Threading.Tasks;

namespace BrickController2.McpServer.Control;

/// <summary>
/// Runs work on the UI thread. Only connect and disconnect use it (pages do the same); stops never do.
/// </summary>
public interface IUiDispatcher
{
    /// <summary>
    /// Runs the action on the UI thread and completes when it completed. Throws <see cref="UiDispatchTimeoutException"/> when the
    /// UI thread did not start the action within the dispatch timeout; the action is then abandoned and never runs.
    /// </summary>
    /// <param name="action">The work.</param>
    /// <param name="dispatchTimeout">How long the UI thread may take to start it.</param>
    /// <param name="token">Cancels the wait for the hand-over.</param>
    Task InvokeAsync(Func<Task> action, TimeSpan dispatchTimeout, CancellationToken token);
}

/// <summary>
/// The UI thread did not start the work within the dispatch timeout (blocked or very busy UI).
/// </summary>
public sealed class UiDispatchTimeoutException : TimeoutException
{
    /// <summary>
    /// Creates the exception.
    /// </summary>
    public UiDispatchTimeoutException() : base("The UI thread did not start the work in time.")
    {
    }
}

/// <summary>
/// Dispatcher over a marshalling function (<c>MainThread.InvokeOnMainThreadAsync</c> in the app, a fake in tests).
/// </summary>
public sealed class MarshalingUiDispatcher : IUiDispatcher
{
    private readonly Func<Func<Task>, Task> _marshal;
    private readonly TimeProvider _time;

    /// <summary>
    /// Creates the dispatcher.
    /// </summary>
    /// <param name="marshal">Runs a function on the UI thread.</param>
    /// <param name="time">Clock for the hand-over timeout.</param>
    public MarshalingUiDispatcher(Func<Func<Task>, Task> marshal, TimeProvider time)
    {
        _marshal = marshal;
        _time = time;
    }

    /// <inheritdoc />
    public async Task InvokeAsync(Func<Task> action, TimeSpan dispatchTimeout, CancellationToken token)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var abandoned = 0;

        var work = _marshal(async () =>
        {
            // Too late: the caller gave up, so the action must not run any more.
            if (Interlocked.CompareExchange(ref abandoned, 0, 0) == 1)
            {
                return;
            }

            started.TrySetResult();
            await action();
        });

        using var limit = new CancellationTokenSource(dispatchTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, token);
        try
        {
            await started.Task.WaitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            Interlocked.Exchange(ref abandoned, 1);
            throw new UiDispatchTimeoutException();
        }

        await work;
    }
}
