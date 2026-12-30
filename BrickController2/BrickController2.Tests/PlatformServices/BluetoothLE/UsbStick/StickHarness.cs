using System;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.PlatformServices.BluetoothLE.UsbStick;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BrickController2.Tests.PlatformServices.BluetoothLE.UsbStick;

/// <summary>
/// Wires a connection, a fake clock, a fake locator and (optionally) a plugged-in fake stick.
/// </summary>
internal sealed class StickHarness : IDisposable
{
    public StickHarness(bool plugged = true, int maxSets = 5, int maxConns = 0, int virtualSets = 0, Microsoft.Extensions.Logging.ILogger<UsbStickConnection>? logger = null)
    {
        Clock = new ManualTimeProvider();
        Locator = new FakeStickLocator();
        Connection = new UsbStickConnection(Locator, logger ?? NullLogger<UsbStickConnection>.Instance, Clock);

        if (plugged)
        {
            Stick = Plug("COM7", maxSets, maxConns, virtualSets);
        }
    }

    public ManualTimeProvider Clock { get; }

    public FakeStickLocator Locator { get; }

    public UsbStickConnection Connection { get; }

    /// <summary>
    /// The stick on COM7 (null if the harness was created unplugged).
    /// </summary>
    public FakeStickDevice? Stick { get; private set; }

    /// <summary>
    /// Plugs a new stick into the given port and returns it (replaces an older one).
    /// </summary>
    public FakeStickDevice Plug(string port, int maxSets = 5, int maxConns = 0, int virtualSets = 0)
    {
        var device = new FakeStickDevice(Clock, maxSets, maxConns) { VirtualSets = virtualSets };
        device.AfterEvent = Connection.WaitForScanCallbacks;
        Locator.Ports[port] = device;
        Stick = device;
        return device;
    }

    /// <summary>
    /// Connects and fails the test if no stick answers.
    /// </summary>
    public async Task<StickSetLease> ConnectAndLeaseAsync()
    {
        bool connected = await RunAsync(Connection.TryConnectAsync(forceProbe: true));
        if (!connected)
        {
            throw new InvalidOperationException("Stick did not connect.");
        }

        return Connection.TryAcquireLease() ?? throw new InvalidOperationException("No lease.");
    }

    /// <summary>
    /// Connects the stick and fails the test if it does not answer (no lease taken).
    /// </summary>
    public async Task ConnectStickAsync()
    {
        if (!await RunAsync(Connection.TryConnectAsync(forceProbe: true)))
        {
            throw new InvalidOperationException("Stick did not connect.");
        }
    }

    /// <summary>
    /// Connects the stick and reserves a GATT link (conn_id) on it.
    /// </summary>
    public async Task<StickGattLink> ConnectAndAcquireLinkAsync()
    {
        await ConnectStickAsync();
        return Connection.TryAcquireLink() ?? throw new InvalidOperationException("No GATT link available.");
    }

    /// <summary>
    /// Fake time that passes per pump step.
    /// </summary>
    private static readonly TimeSpan PumpStep = TimeSpan.FromMilliseconds(10);

    /// <summary>
    /// Upper bound of the real-time yields spent per pump step waiting for the thread pool (about 1 ms each,
    /// longer when the machine is busy). Other tests share the pool, so it may never be completely quiet.
    /// </summary>
    private const int MaxSettleYields = 20;

    /// <summary>
    /// Advances the fake clock in small steps until the task completes, then returns its result.
    /// Fails after a generous fake-time budget.
    /// </summary>
    public async Task<T> RunAsync<T>(Task<T> task)
    {
        await PumpWhileAsync(() => !task.IsCompleted, TimeSpan.FromSeconds(30));
        return await task;
    }

    /// <summary>
    /// Same as <see cref="RunAsync{T}"/> for tasks without a result.
    /// </summary>
    public async Task RunAsync(Task task)
    {
        await PumpWhileAsync(() => !task.IsCompleted, TimeSpan.FromSeconds(30));
        await task;
    }

    /// <summary>
    /// Advances the fake clock by the given time in 10 ms steps, yielding to continuations.
    /// </summary>
    public async Task PumpAsync(TimeSpan span)
    {
        for (var elapsed = TimeSpan.Zero; elapsed < span; elapsed += PumpStep)
        {
            await StepAsync();
        }

        // The last step may have started work that is still on its way: let it land before the caller looks.
        await SettleAsync();
    }

    /// <summary>
    /// Pumps until the condition holds (or the fake-time budget is exhausted) and returns whether it held.
    /// Fake time only moves in steps while the condition does not hold yet.
    /// </summary>
    public async Task<bool> PumpUntilAsync(Func<bool> condition, TimeSpan? budget = null)
    {
        await PumpWhileAsync(() => !condition(), budget ?? TimeSpan.FromSeconds(10));

        // The condition may be the first visible sign of a longer chain: let its tail finish before the caller goes on.
        await SettleAsync();
        return condition();
    }

    /// <summary>
    /// The idle close delay of the connection (it closes the port this long after the last user went away).
    /// </summary>
    public static readonly TimeSpan IdleCloseDelay = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Pumps until the connection is <see cref="UsbStickState.Idle"/> (port closed) and asserts that exactly the idle close
    /// delay passed on the fake clock since <paramref name="since"/>. The pump waits do not limit the fake time any more,
    /// so without this check a wrong delay (too short or too long) would go unnoticed.
    /// </summary>
    /// <param name="since">Fake time at which the last user was released.</param>
    public async Task RequireIdleCloseAsync(TimeSpan since)
    {
        await RequireAsync(() => Connection.Status.State == UsbStickState.Idle, "the idle close");

        // the pump moves in 10 ms steps and the release itself may need a few steps: a small tolerance, never less than the delay
        var elapsed = Clock.Now - since;
        elapsed.Should().BeGreaterThanOrEqualTo(IdleCloseDelay, "the port must not close before the idle close delay");
        elapsed.Should().BeLessThanOrEqualTo(IdleCloseDelay + TimeSpan.FromMilliseconds(500), "the port closes right after the idle close delay");
    }

    /// <summary>
    /// Pumps until the condition holds and fails the test with a clear message if it never does. Use it instead of a
    /// fixed <see cref="PumpAsync"/> before asserting a state that is reached over several thread pool hops.
    /// </summary>
    public async Task RequireAsync(Func<bool> condition, string expectation, TimeSpan? budget = null)
    {
        bool reached = await PumpUntilAsync(condition, budget);
        Assert.True(reached, $"Timed out waiting for: {expectation}");
    }

    /// <summary>
    /// Real time that every wait gets at least, whatever its fake-time budget says. Some conditions depend on real
    /// threads (the notification delivery thread, the transport read thread), not on the fake clock: on a heavily
    /// loaded machine a fake-time budget of a few thousand steps can be used up before such a thread was scheduled
    /// often enough. A wait that has really failed still ends, after this time at the latest.
    /// </summary>
    private static readonly TimeSpan MinRealWait = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Runs pump steps while <paramref name="keepGoing"/> holds. It ends when the fake-time budget is used up and
    /// at least <see cref="MinRealWait"/> of real time has passed.
    /// </summary>
    private async Task PumpWhileAsync(Func<bool> keepGoing, TimeSpan budget)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        for (var elapsed = TimeSpan.Zero; (elapsed < budget || started.Elapsed < MinRealWait) && keepGoing(); elapsed += PumpStep)
        {
            await StepAsync();
        }
    }

    /// <summary>
    /// One pump step: moves the fake clock forward and waits until the work this triggered has run.
    /// </summary>
    private async Task StepAsync()
    {
        Clock.Advance(PumpStep);
        await SettleAsync();
    }

    /// <summary>
    /// Yields to the thread pool (at least once) until it has no queued work left, so that the continuations
    /// started by the last clock step have been picked up before fake time moves on. Without this, a loaded
    /// machine (CI, parallel tests) lets the fake clock run ahead of the code under test: virtual time-outs fire
    /// although nothing is wrong. Bounded, because other tests share the pool and may keep it busy.
    /// </summary>
    private static async Task SettleAsync()
    {
        for (int i = 0; i < MaxSettleYields; i++)
        {
            await Task.Delay(1);
            if (ThreadPool.PendingWorkItemCount == 0)
            {
                return;
            }
        }
    }

    public void Dispose() => Connection.Dispose();
}
