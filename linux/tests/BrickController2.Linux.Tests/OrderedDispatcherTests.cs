// Tests of the OrderedDispatcher: the MAUI MainThread hook, ordered delivery of core notifications, InvokeOnMainThreadAsync.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.ComponentModel;
using System.Reflection;
using System.Threading.Tasks;
using BrickController2.Helpers;
using BrickController2.Linux.Platform;
using FluentAssertions;
using Microsoft.Maui.ApplicationModel;
using Xunit;

namespace BrickController2.Linux.Tests;

/// <summary>
/// The MAUI hook is process wide and <c>Install</c> registers one shared dispatcher, so the tests only look at their own
/// objects and actions (other tests may post to the same dispatcher in parallel) and never uninstall it. Every completion
/// source runs its continuations asynchronously: otherwise the continuation of a test would run on the dispatcher thread and
/// the test framework would go on to run the next test there, which would then look like the main thread.
/// </summary>
public class OrderedDispatcherTests
{
    /// <summary>
    /// A core object that raises notifications the way the view models do (through the protected core method).
    /// </summary>
    private sealed class Probe : NotifyPropertyChangedSource
    {
        /// <summary>
        /// Raises a notification for the given property name.
        /// </summary>
        /// <param name="name">Property name to report.</param>
        public void Raise(string name) => RaisePropertyChanged(name);
    }

    /// <summary>
    /// Contract test: the non-public MAUI method the dispatcher relies on still exists with this signature. When a MAUI
    /// update breaks it, this test (and Install) name the problem instead of the host failing at the first notification.
    /// </summary>
    [Fact]
    public void MauiHookExistsWithTheExpectedSignature()
    {
        var hook = typeof(MainThread).GetMethod(
            "SetCustomImplementation",
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            types: new[] { typeof(Func<bool>), typeof(Action<Action>) },
            modifiers: null);

        hook.Should().NotBeNull("the Linux host plugs its main thread into MAUI through this method");
        OrderedDispatcher.FindHook().Should().BeSameAs(hook);
    }

    /// <summary>
    /// Install may be called by every composition root; a second call must not fail.
    /// </summary>
    [Fact]
    public void InstallIsRepeatable()
    {
        OrderedDispatcher.Install();
        var again = () => OrderedDispatcher.Install();

        again.Should().NotThrow();
    }

    /// <summary>
    /// A notification of a core object reaches its observers in order, on the dispatcher thread and not on the raising thread.
    /// </summary>
    [Fact]
    public async Task NotificationsAreDeliveredInOrderOnTheDispatcherThread()
    {
        // leave the current thread: a test runner thread may have been captured by the dispatcher thread
        await Task.Run(async () =>
        {
            OrderedDispatcher.Install();
            var testThread = Environment.CurrentManagedThreadId;
            var probe = new Probe();
            var names = new List<string>();
            var threads = new HashSet<int>();
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            probe.PropertyChanged += (_, e) =>
            {
                lock (names)
                {
                    names.Add(e.PropertyName!);
                    threads.Add(Environment.CurrentManagedThreadId);
                    if (names.Count == 100)
                    {
                        done.TrySetResult();
                    }
                }
            };

            for (var i = 0; i < 100; i++)
            {
                probe.Raise("P" + i);
            }

            await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
            lock (names)
            {
                names.Should().Equal(Enumerable.Range(0, 100).Select(i => "P" + i));
                threads.Should().HaveCount(1, "one dispatcher thread delivers everything");
                threads.Should().NotContain(testThread);
            }
        });
    }

    /// <summary>
    /// An observer that throws does not stop the delivery of later notifications.
    /// </summary>
    [Fact]
    public async Task ThrowingObserverDoesNotStopLaterDeliveries()
    {
        // leave the current thread: a test runner thread may have been captured by the dispatcher thread
        await Task.Run(async () =>
        {
            OrderedDispatcher.Install();
            var probe = new Probe();
            var delivered = new ConcurrentQueue<string>();
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            probe.PropertyChanged += (_, e) =>
            {
                delivered.Enqueue(e.PropertyName!);
                if (e.PropertyName == "Bad")
                {
                    throw new InvalidOperationException("observer failure");
                }

                if (e.PropertyName == "Last")
                {
                    done.TrySetResult();
                }
            };

            probe.Raise("First");
            probe.Raise("Bad");
            probe.Raise("Last");

            await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
            delivered.Should().Equal("First", "Bad", "Last");
        });
    }

    /// <summary>
    /// InvokeOnMainThreadAsync called from a pool thread completes and runs on the dispatcher thread.
    /// </summary>
    [Fact]
    public async Task InvokeOnMainThreadAsyncRunsOnTheDispatcherThread()
    {
        // leave the current thread: a test runner thread may have been captured by the dispatcher thread
        await Task.Run(async () =>
        {
            OrderedDispatcher.Install();
            var testThread = Environment.CurrentManagedThreadId;
            // asked before the await: MAUI completes the awaited task on the dispatcher thread, so the code after it runs there
            var testThreadIsMain = MainThread.IsMainThread;

            var ranOn = await MainThread.InvokeOnMainThreadAsync(() => Environment.CurrentManagedThreadId)
                .WaitAsync(TimeSpan.FromSeconds(10));

            ranOn.Should().NotBe(testThread);
            testThreadIsMain.Should().BeFalse("the test thread is not the dispatcher thread");
        });
    }

    /// <summary>
    /// InvokeOnMainThreadAsync called from the dispatcher thread itself runs inline and cannot deadlock.
    /// </summary>
    [Fact]
    public async Task InvokeOnMainThreadAsyncFromTheDispatcherThreadCompletes()
    {
        // leave the current thread: a test runner thread may have been captured by the dispatcher thread
        await Task.Run(async () =>
        {
            OrderedDispatcher.Install();
            var probe = new Probe();
            var result = new TaskCompletionSource<(bool IsMain, int Value)>(TaskCreationOptions.RunContinuationsAsynchronously);
            probe.PropertyChanged += (_, _) =>
            {
                // here we are on the dispatcher thread; blocking on the async call would deadlock if it were queued behind us
                var isMain = MainThread.IsMainThread;
                var value = MainThread.InvokeOnMainThreadAsync(() => 42).GetAwaiter().GetResult();
                result.TrySetResult((isMain, value));
            };

            probe.Raise("X");

            var (isMain, value) = await result.Task.WaitAsync(TimeSpan.FromSeconds(10));
            isMain.Should().BeTrue();
            value.Should().Be(42);
        });
    }

    /// <summary>
    /// A notification raised on the dispatcher thread itself (by an observer) is delivered inline, nested in that observer,
    /// not queued behind it: this is what MAUI does on its main thread and what the class documentation promises.
    /// </summary>
    [Fact]
    public async Task NotificationRaisedOnTheDispatcherThreadIsDeliveredInline()
    {
        // leave the current thread: a test runner thread may have been captured by the dispatcher thread
        await Task.Run(async () =>
        {
            OrderedDispatcher.Install();
            var outer = new Probe();
            var inner = new Probe();
            var events = new ConcurrentQueue<string>();
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            inner.PropertyChanged += (_, _) => events.Enqueue("inner");
            outer.PropertyChanged += (_, _) =>
            {
                events.Enqueue("outer-start");
                inner.Raise("I");
                events.Enqueue("outer-end");
                done.TrySetResult();
            };

            outer.Raise("O");

            await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
            events.Should().Equal("outer-start", "inner", "outer-end");
        });
    }
}
