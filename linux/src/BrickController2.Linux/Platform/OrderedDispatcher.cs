// OrderedDispatcher: delivers the property change notifications of the core on a headless host.
using System;
using System.Threading;
using System.Threading.Channels;

namespace BrickController2.Linux.Platform;

/// <summary>
/// The core posts every <c>PropertyChanged</c> notification to the MAUI main thread. A headless host has no such thread
/// (and the MAUI reference assembly throws), so the notifications are queued here and delivered one after the other on a
/// single background thread: the order of the notifications is kept (like on the main thread) and an observer that throws
/// or blocks cannot disturb the code that raised the change.
/// </summary>
public sealed class OrderedDispatcher
{
    private static readonly Lazy<OrderedDispatcher> Shared = new(() => new OrderedDispatcher());

    private readonly Channel<Action> _queue = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions { SingleReader = true });

    private OrderedDispatcher()
    {
        // a dedicated background thread: it must not occupy a pool thread and must not keep the process alive
        new Thread(Run) { IsBackground = true, Name = "bc2-property-changed" }.Start();
    }

    /// <summary>
    /// Makes the core use this dispatcher for its change notifications. Safe to call repeatedly.
    /// </summary>
    public static void Install() => Helpers.NotifyPropertyChangedSource.Dispatch = Shared.Value.Post;

    /// <summary>
    /// Queues an action; never blocks and never throws.
    /// </summary>
    /// <param name="action">Action to run on the dispatcher thread.</param>
    public void Post(Action action) => _queue.Writer.TryWrite(action);

    /// <summary>
    /// Worker loop: runs the queued actions in order and drops the exception of an observer.
    /// </summary>
    private void Run()
    {
        var reader = _queue.Reader;
        while (reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
        {
            while (reader.TryRead(out var action))
            {
                try
                {
                    action();
                }
                catch (Exception)
                {
                    // an observer failed: the change itself already happened, nothing to undo here
                }
            }
        }
    }
}
