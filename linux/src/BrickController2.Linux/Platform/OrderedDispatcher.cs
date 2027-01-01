// OrderedDispatcher: the "main thread" of the headless host, installed into the MAUI MainThread class.
using System;
using System.Reflection;
using System.Threading;
using System.Threading.Channels;

namespace BrickController2.Linux.Platform;

/// <summary>
/// The core posts every <c>PropertyChanged</c> notification (and a few other actions) to the MAUI main thread with
/// <c>MainThread.BeginInvokeOnMainThread</c>. A headless host has no such thread and the MAUI reference assembly throws,
/// so this class plays the main thread: actions are queued and run one after the other on a single background thread. The
/// order of the notifications is kept (like on the main thread) and an observer that throws or blocks cannot disturb the
/// code that raised the change.
/// The dispatcher is plugged into MAUI through the non-public <c>MainThread.SetCustomImplementation</c> hook of
/// <c>Microsoft.Maui.Essentials</c>, so the core needs no host specific code.
/// <para>
/// Re-entrancy: <c>MainThread.BeginInvokeOnMainThread</c> runs the action inline when it is called on the "main thread".
/// A <c>PropertyChanged</c> raised by an observer that itself runs on the dispatcher thread is therefore delivered inline
/// (nested, before that observer returns) instead of being queued behind the pending actions, exactly like on a real
/// MAUI main thread. Observers must tolerate this nesting.
/// </para>
/// </summary>
public sealed class OrderedDispatcher
{
    private static readonly Lazy<OrderedDispatcher> Shared = new(() => new OrderedDispatcher());

    // serializes Install so that concurrent first calls register the hook only once
    private static readonly object InstallLock = new();

    private static bool _installed;

    private readonly Channel<Action> _queue = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions { SingleReader = true });

    // managed id of the worker thread; set in the constructor before the thread starts and never changed, IsMainThread compares against it
    private readonly int _threadId;

    private OrderedDispatcher()
    {
        // a dedicated background thread: it must not occupy a pool thread and must not keep the process alive
        var thread = new Thread(Run) { IsBackground = true, Name = "bc2-property-changed" };
        _threadId = thread.ManagedThreadId;
        thread.Start();
    }

    /// <summary>
    /// Makes MAUI <c>MainThread</c> use this dispatcher. Safe to call repeatedly.
    /// Throws <see cref="InvalidOperationException"/> when the MAUI hook is missing or has another signature.
    /// </summary>
    public static void Install()
    {
        lock (InstallLock)
        {
            if (_installed)
            {
                return;
            }

            var dispatcher = Shared.Value;
            FindHook().Invoke(null, new object[]
            {
                new Func<bool>(dispatcher.IsDispatcherThread),
                new Action<Action>(dispatcher.Post),
            });
            _installed = true;
        }
    }

    /// <summary>
    /// Finds <c>MainThread.SetCustomImplementation(Func&lt;bool&gt;, Action&lt;Action&gt;)</c> by reflection.
    /// </summary>
    /// <returns>The hook method.</returns>
    internal static MethodInfo FindHook()
    {
        var mainThread = typeof(Microsoft.Maui.ApplicationModel.MainThread);
        var hook = mainThread.GetMethod(
            "SetCustomImplementation",
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            types: new[] { typeof(Func<bool>), typeof(Action<Action>) },
            modifiers: null);

        if (hook is null)
        {
            var version = mainThread.Assembly.GetName().Version;
            throw new InvalidOperationException(
                $"The MAUI method {mainThread.FullName}.SetCustomImplementation(Func<bool>, Action<Action>) was not found in " +
                $"{mainThread.Assembly.GetName().Name} {version}; the Linux host needs it to deliver the main thread work. " +
                "The MAUI Essentials version changed incompatibly.");
        }

        return hook;
    }

    /// <summary>
    /// Queues an action; never blocks and never throws.
    /// </summary>
    /// <param name="action">Action to run on the dispatcher thread.</param>
    public void Post(Action action) => _queue.Writer.TryWrite(action);

    /// <summary>
    /// True only on the dispatcher thread: code awaited there must be posted instead of run inline, otherwise
    /// <c>InvokeOnMainThreadAsync</c> called from another thread could deadlock.
    /// </summary>
    private bool IsDispatcherThread() => Environment.CurrentManagedThreadId == _threadId;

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
