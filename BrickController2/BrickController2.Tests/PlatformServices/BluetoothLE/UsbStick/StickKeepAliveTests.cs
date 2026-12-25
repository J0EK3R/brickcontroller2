// Tests of the stick keep-alive and receive path after the hardware log of tasks 009/010 (Windows, VS debugger):
// the PING must not depend on the thread pool / callbacks / slow close, and the trace must never block.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.Diagnostics;
using BrickController2.PlatformServices.BluetoothLE.UsbStick;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BrickController2.Tests.PlatformServices.BluetoothLE.UsbStick;

/// <summary>
/// Keep-alive, event dispatch and trace behaviour of the stick connection.
/// </summary>
public class StickKeepAliveTests
{
    /// <summary>
    /// A blocking event handler (stands in for a "UI"/notification callback) must not stall the read thread:
    /// feeding more bytes returns at once and PINGs keep flowing across the blocked period.
    /// </summary>
    [Fact]
    public async Task BlockedEventHandler_DoesNotBlockReadThread_AndPingKeepsFlowing()
    {
        using var h = new StickHarness(maxConns: 4);
        await h.ConnectStickAsync();
        h.Stick!.AfterEvent = null;                       // the test does not wait for dispatch
        using var release = new ManualResetEventSlim(false);
        var seen = new List<byte>();
        var scanner = new StickScanner(h.Connection, _ => release.Wait(TimeSpan.FromSeconds(10)), new StickAddressBook(), NullLogger.Instance);
        (await h.RunAsync(scanner.StartAsync())).Should().BeTrue();
        var peripheral = h.Stick.AddPeripheral(GattFixtures.MkDiy());
        int pingsBefore = h.Stick.Requests(StickProtocol.TypePing).Count;

        // Events whose handlers block ("UI busy"); the feeding thread (= transport read thread) must come back.
        var feed = Task.Run(() => { for (int i = 0; i < 5; i++) { h.Stick.EmitAdvertising(peripheral); } });
        feed.Wait(TimeSpan.FromSeconds(3)).Should().BeTrue("the read thread must never run the callbacks itself");

        await h.RequireAsync(() => h.Stick.Requests(StickProtocol.TypePing).Count > pingsBefore + 5, "PING to continue while the callbacks block", TimeSpan.FromSeconds(20));
        h.Stick.Requests(StickProtocol.TypePing).Count.Should().BeGreaterThan(pingsBefore + 5, "PING (200 ms) continues while callbacks block");
        h.Connection.Status.State.Should().Be(UsbStickState.Connected);

        release.Set();
        scanner.WaitUntilDelivered(TimeSpan.FromSeconds(5));
        await h.RunAsync(scanner.StopAsync());
        seen.Should().BeEmpty();
    }

    /// <summary>
    /// Events are delivered in arrival order on one consumer even though they leave the read thread.
    /// </summary>
    [Fact]
    public void Session_DispatchesEventsInOrder_OffTheReadThread()
    {
        var clock = new ManualTimeProvider();
        var transport = new FakeStickTransport("COM1", null);
        using var session = new StickSession(transport, clock, NullLogger.Instance);
        var order = new List<int>();
        int handlerThread = -1;
        session.EventReceived += frame =>
        {
            handlerThread = Environment.CurrentManagedThreadId;
            Thread.Sleep(2);                                  // slow handler
            lock (order) { order.Add(frame.Payload[0]); }
        };
        session.Open();

        int readThread = Environment.CurrentManagedThreadId;
        var sw = Stopwatch.StartNew();
        for (byte i = 0; i < 20; i++)
        {
            transport.Receive(StickFrameEncoder.Encode(StickProtocol.TypeEvtButton, 0, [i]));
        }

        sw.ElapsedMilliseconds.Should().BeLessThan(30, "20 x 2 ms of handler time must not be spent on the read thread");
        session.WaitForEventsDispatched(TimeSpan.FromSeconds(5)).Should().BeTrue();
        lock (order) { order.Should().Equal(Enumerable.Range(0, 20)); }
        handlerThread.Should().NotBe(readThread);
    }

    /// <summary>
    /// The port needs a long time to close (SerialPort.Close): PINGs continue until it is really closed, so the
    /// stick never runs into its keep-alive timeout while the host side is still closing.
    /// </summary>
    [Fact]
    public async Task IdleClose_KeepsSendingPing_UntilThePortIsReallyClosed()
    {
        using var gate = new ManualResetEventSlim(false);   // declared first: disposed after the harness
        using var h = new StickHarness();
        var lease = await h.ConnectAndLeaseAsync();
        h.Locator.Created.Last(t => t.WasOpened).CloseGate = gate;   // closing blocks until the gate opens
        lease.Dispose();                                    // last user gone: idle timer starts

        // Let the idle delay (5 s) pass: the close starts and blocks inside the transport.
        (await h.PumpUntilAsync(() => h.Connection.Status.State == UsbStickState.Idle)).Should().BeTrue();
        int pingsAtClose = h.Stick!.Requests(StickProtocol.TypePing).Count;

        await h.PumpAsync(TimeSpan.FromSeconds(1.5));       // 1.5 s while the port is still closing (time must pass: the stick would time out)
        await h.RequireAsync(() => h.Stick.Requests(StickProtocol.TypePing).Count > pingsAtClose + 3, "PING to continue while the port closes");
        h.Stick.Requests(StickProtocol.TypePing).Count.Should().BeGreaterThan(pingsAtClose + 3, "PING must continue while the port closes");
        h.Stick.HasSession.Should().BeTrue("the stick must not have timed out");

        gate.Set();                                         // the port is closed now
        var closedPort = h.Locator.Created.Last(t => t.WasOpened);
        await h.RequireAsync(() => !closedPort.IsOpen, "the port to be closed");
        int pingsAfterClose = h.Stick.Requests(StickProtocol.TypePing).Count;
        await h.PumpAsync(TimeSpan.FromSeconds(1));
        h.Stick.Requests(StickProtocol.TypePing).Count.Should().Be(pingsAfterClose, "no PING on a closed port");
    }

    /// <summary>
    /// A stick that stops sending frames altogether is declared lost (PONG not needed for the PING itself).
    /// </summary>
    [Fact]
    public async Task SilentStick_IsDeclaredLost_ByMissingFramesNotByPongRoundTrips()
    {
        using var h = new StickHarness();
        var lease = await h.ConnectAndLeaseAsync();
        h.Stick!.Silent = true;

        (await h.PumpUntilAsync(() => h.Connection.Status.State == UsbStickState.Lost)).Should().BeTrue();
        lease.Dispose();
    }

    /// <summary>
    /// A stick silent for less than the 2 s limit is not declared lost.
    /// </summary>
    [Fact]
    public async Task SilentStick_IsNotLost_Before2Seconds()
    {
        using var h = new StickHarness();
        var lease = await h.ConnectAndLeaseAsync();
        h.Stick!.Silent = true;

        await h.PumpAsync(TimeSpan.FromSeconds(1.5));
        h.Connection.Status.State.Should().Be(UsbStickState.Connected);
        lease.Dispose();
    }

    /// <summary>
    /// A pump tick that came more than two intervals after the previous one (stalled host) is "late" and gives no verdict.
    /// </summary>
    [Theory]
    [InlineData(100, false)]
    [InlineData(400, false)]
    [InlineData(401, true)]
    [InlineData(5000, true)]
    public void LateTick_IsDetected_AfterTwoIntervals(int sinceLastMs, bool expectedLate)
    {
        UsbStickConnection.IsLateTick(TimeSpan.FromMilliseconds(sinceLastMs), TimeSpan.FromMilliseconds(200)).Should().Be(expectedLate);
    }

    /// <summary>
    /// Stopping the pump thread while it wakes up must never throw on the background thread (it would kill the app).
    /// </summary>
    [Fact]
    public async Task PingPump_ShutdownRace_NeverCrashes()
    {
        var unhandled = new List<Exception>();
        UnhandledExceptionEventHandler handler = (_, e) => { lock (unhandled) { unhandled.Add((Exception)e.ExceptionObject); } };
        AppDomain.CurrentDomain.UnhandledException += handler;
        try
        {
            for (int i = 0; i < 100; i++)
            {
                using var h = new StickHarness();
                var lease = await h.ConnectAndLeaseAsync();
                lease.Dispose();
                await Task.Delay(i % 5);                    // varies where the pump thread is while it is stopped
            }

            await Task.Delay(300);                          // let all pump threads exit
        }
        finally
        {
            AppDomain.CurrentDomain.UnhandledException -= handler;
        }

        lock (unhandled) { unhandled.Should().BeEmpty(); }
    }

    // UsbStickTrace.Write is [Conditional("DEBUG")]: in Release builds no line is ever queued, so this test can only
    // observe the trace in Debug builds.
#if DEBUG
    /// <summary>
    /// The trace never blocks its callers, however slow the debugger output is, keeps the newest lines and
    /// reports how many were dropped.
    /// The sink is blocked completely (a gate instead of a "slow" sleep): if <c>Write</c> ever waited for the sink,
    /// the producer could not finish while the gate is closed. That replaces a wall-clock limit, which is not
    /// reliable on a busy machine. The queue is shared with every other test that traces, so all checks look at
    /// this test's own marker lines only.
    /// </summary>
    [Fact]
    public void Trace_DoesNotBlockCallers_AndReportsDroppedLines()
    {
        const int total = UsbStickTrace.QueueCapacity * 2;
        string marker = $"[trace-test {Guid.NewGuid():N}]";
        var lines = new List<string>();
        // Deliberately not disposed: the sink lambda below may still run on the shared trace writer thread after this
        // test ended, and Wait on a disposed event would throw there. Without a wait handle it holds no resources.
        var gate = new ManualResetEventSlim(false);
        var old = UsbStickTrace.Sink;
        UsbStickTrace.Sink = line =>
        {
            gate.Wait();                                  // a "debugger" that does not return until released
            lock (lines) { lines.Add(line); }
        };
        try
        {
            // The producer runs on its own thread so that a blocking Write fails the test instead of hanging it.
            var producer = Task.Run(() =>
            {
                for (int i = 0; i < total; i++)
                {
                    UsbStickTrace.Write($"{marker} line {i}");
                }
            });
            producer.Wait(TimeSpan.FromSeconds(60)).Should().BeTrue("enqueueing must not wait for the sink");

            gate.Set();
            SpinWait.SpinUntil(() => { lock (lines) { return lines.Any(l => l.Contains(marker) && l.EndsWith($"line {total - 1}")); } }, TimeSpan.FromSeconds(60))
                .Should().BeTrue("the newest line must survive the overflow");

            string[] own;
            lock (lines) { own = lines.Where(l => l.Contains(marker)).ToArray(); }

            own.Should().OnlyContain(l => l.Contains("[USBSTICK]") && l.Contains(" t"), "every line carries the prefix, time and thread id");
            own.Length.Should().BeLessThan(total, "the overflow dropped older lines");

            // The queue keeps the newest lines overall, so this test's survivors are one unbroken run that ends with
            // the last line. Only the single line the writer already held when the queue filled up may precede it.
            int[] numbers = own.Select(l => int.Parse(l[(l.LastIndexOf(' ') + 1)..])).ToArray();
            int start = numbers.Length - 1;
            while (start > 0 && numbers[start - 1] == numbers[start] - 1)
            {
                start--;
            }

            int[] kept = numbers[start..];
            start.Should().BeLessThanOrEqualTo(1, "only the line held by the writer may be separate from the newest lines");
            kept[0].Should().BeGreaterThan(1, "the oldest lines are the ones that were dropped");
            kept.Should().Equal(Enumerable.Range(kept[0], total - kept[0]), "the newest lines are kept, in order");

            // The writer reports the loss; other tests may have dropped lines too, so at least this test's share is required.
            long reported;
            lock (lines) { reported = lines.Where(l => l.Contains("overflow")).Sum(l => long.Parse(Regex.Match(l, @"overflow: (\d+)").Groups[1].Value)); }
            reported.Should().BeGreaterThanOrEqualTo(total - own.Length, "the dropped lines are reported");
        }
        finally
        {
            gate.Set();                                   // never leave the writer thread parked on the gate
            UsbStickTrace.Sink = old;
        }
    }
#endif
}
