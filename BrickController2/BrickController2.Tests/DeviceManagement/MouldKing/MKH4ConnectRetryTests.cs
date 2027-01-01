// Tests of the MKH4.0 connect: a link that is lost during the connect setup is noticed at once, "Connected" is only
// reported when the module answered, and a lost attempt is repeated. A scripted fake BLE stack and a manual clock
// are used, so the tests contain no wall-clock assertions.

using BrickController2.DeviceManagement;
using BrickController2.DeviceManagement.MouldKing;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.Protocols;
using BrickController2.Settings;
using FluentAssertions;
using Moq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace BrickController2.Tests.DeviceManagement.MouldKing;

/// <summary>
/// Connect behaviour of <see cref="MKH4"/> with lost links, silent modules and cancellation.
/// </summary>
public class MKH4ConnectRetryTests
{
    /// <summary>
    /// Step of the manual clock while a test waits for code that sleeps (the request retry delay is 100 ms).
    /// </summary>
    private static readonly TimeSpan ClockStep = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Real time a test waits for something before it fails (a failing test must not hang for minutes).
    /// </summary>
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(5);

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    /// <summary>
    /// A device with its fake BLE stack, manual clock and a record of everything the UI could observe.
    /// </summary>
    private sealed class Rig
    {
        public Rig(Func<int, FakeLinkScript> scripts)
        {
            Hub = new FakeMkh4Hub(scripts) { Clock = Time };
            Device = new MKH4("Module", "address", Array.Empty<NamedSetting>(), Mock.Of<IDeviceRepository>(), Hub, Time);
            Hub.StateProbe = () => Device.DeviceState;
        }

        public ManualTimeProvider Time { get; } = new();

        public FakeMkh4Hub Hub { get; }

        public MKH4 Device { get; }

        /// <summary>
        /// Number of calls of the onDeviceDisconnected callback.
        /// </summary>
        public int DisconnectCallbacks;

        /// <summary>
        /// The DeviceState at the moment of every platform call (see <see cref="FakeMkh4Hub.Observed"/>).
        /// </summary>
        public IReadOnlyList<(string Call, DeviceState State)> Observed
        {
            get
            {
                lock (Hub.Observed)
                {
                    return Hub.Observed.ToArray();
                }
            }
        }

        public Task<DeviceConnectionResult> ConnectAsync(CancellationToken token, bool startOutput = false)
            => Device.ConnectAsync(false, _ => Interlocked.Increment(ref DisconnectCallbacks), Array.Empty<ChannelConfiguration>(), startOutput, false, token);

        /// <summary>
        /// Runs the clock until the task is done (code that sleeps on the manual clock needs this).
        /// A failing test must not hang: after <see cref="WaitLimit"/> of real time the assertion fails.
        /// </summary>
        public async Task<T> RunAsync<T>(Task<T> task)
        {
            var watch = Stopwatch.StartNew();
            while (!task.IsCompleted && watch.Elapsed < WaitLimit)
            {
                Time.Advance(ClockStep);
                await Task.Delay(1, TestToken);
            }

            task.IsCompleted.Should().BeTrue("the task must end within {0} of real time", WaitLimit);
            return await task;
        }

        /// <summary>
        /// Waits (without moving the clock) until the condition holds, fails after <see cref="WaitLimit"/>.
        /// </summary>
        public static async Task WaitUntilAsync(Func<bool> condition)
        {
            var watch = Stopwatch.StartNew();
            while (!condition() && watch.Elapsed < WaitLimit)
            {
                await Task.Delay(1, TestToken);
            }

            condition().Should().BeTrue("the awaited situation must come within {0} of real time", WaitLimit);
        }

        /// <summary>
        /// Awaits a task that needs no clock movement; fails after <see cref="WaitLimit"/> instead of hanging.
        /// </summary>
        public static async Task<T> ResultAsync<T>(Task<T> task)
        {
            await task.WaitAsync(WaitLimit, TestToken);
            return await task;
        }

        /// <summary>
        /// Awaits a task without a result, see <see cref="ResultAsync{T}"/>.
        /// </summary>
        public static Task CompletesAsync(Task task) => task.WaitAsync(WaitLimit, TestToken);
    }

    private static FakeLinkScript Healthy => new();

    [Fact]
    public async Task LinkLostRightAfterConnect_SecondAttemptSucceeds()
    {
        var rig = new Rig(i => i == 0 ? new FakeLinkScript { LoseOnConnect = true } : Healthy);

        var result = await rig.RunAsync(rig.ConnectAsync(TestToken));

        result.Should().Be(DeviceConnectionResult.Ok);
        rig.Device.DeviceState.Should().Be(DeviceState.Connected);
        rig.Hub.Links.Should().HaveCount(2);
        rig.Hub.Links[0].Writes.Should().BeEmpty("the lost attempt must stop before it sends anything");
        rig.Hub.Links[0].DisconnectCalls.Should().Be(1);
        rig.DisconnectCallbacks.Should().Be(0, "the lost attempt was retried, the caller must not hear about it");
    }

    [Fact]
    public async Task LinkLostRightAfterConnect_NeverReportsConnectedForTheDeadAttempt()
    {
        var rig = new Rig(i => i == 0 ? new FakeLinkScript { LoseOnConnect = true } : Healthy);

        await rig.RunAsync(rig.ConnectAsync(TestToken));

        // every platform call saw the honest state: the dead attempt is torn down as "Disconnecting" and the
        // second attempt starts from "Connecting", the UI never saw "Connected" in between
        rig.Observed.Should().Equal(
            ("connect:0", DeviceState.Connecting),
            ("disconnect:0", DeviceState.Disconnecting),
            ("connect:1", DeviceState.Connecting));
        rig.Observed.Should().NotContain(o => o.State == DeviceState.Connected);
    }

    [Fact]
    public async Task LinkLostDuringSetup_StopsWithoutRepeatingTheRequest()
    {
        // the link breaks when the first request is written (the failing traffic of the hardware showed ~120 repeated writes)
        var rig = new Rig(i => i == 0 ? new FakeLinkScript { LoseOnFirstWrite = true } : Healthy);

        var result = await rig.RunAsync(rig.ConnectAsync(TestToken));

        result.Should().Be(DeviceConnectionResult.Ok);
        rig.Hub.Links[0].Writes.Should().Equal("T041AABBW");
        rig.DisconnectCallbacks.Should().Be(0);
    }

    [Fact]
    public async Task LinkDroppedWithoutCallback_IsNoticedByTheFailedWrite()
    {
        var rig = new Rig(i => i == 0 ? new FakeLinkScript { SilentDropOnConnect = true } : Healthy);

        var result = await rig.RunAsync(rig.ConnectAsync(TestToken));

        result.Should().Be(DeviceConnectionResult.Ok);
        rig.Hub.Links.Should().HaveCount(2);
        rig.Hub.Links[0].SetupWriteAttempts.Should().Be(0, "the dead link is noticed when the subscription fails");
    }

    [Fact]
    public async Task LinkLostSilentlyAtTheFirstWrite_IsNotWrittenToAgain()
    {
        // the write fails because the link is gone, no callback: the failed write must end the attempt at once
        var rig = new Rig(i => i == 0 ? new FakeLinkScript { SilentDropOnFirstWrite = true } : Healthy);

        var result = await rig.RunAsync(rig.ConnectAsync(TestToken));

        result.Should().Be(DeviceConnectionResult.Ok);
        rig.Hub.Links.Should().HaveCount(2);
        rig.Hub.Links[0].SetupWriteAttempts.Should().Be(1, "the request must not be repeated on a dead link");
    }

    [Fact]
    public async Task FailedWritesOnAWorkingLink_AreRepeatedAndNoLinkLoss()
    {
        // transient write errors while the link is up: no retry of the whole connect, the request is repeated
        var rig = new Rig(_ => new FakeLinkScript { FailFirstWrites = 3 });

        var result = await rig.RunAsync(rig.ConnectAsync(TestToken));

        result.Should().Be(DeviceConnectionResult.Ok);
        rig.Hub.Links.Should().ContainSingle();
    }

    [Fact]
    public async Task LinkLostOnEveryAttempt_EndsWithErrorAndNeverReportsConnected()
    {
        var rig = new Rig(_ => new FakeLinkScript { LoseOnConnect = true });

        var result = await rig.RunAsync(rig.ConnectAsync(TestToken));

        result.Should().Be(DeviceConnectionResult.Error);
        rig.Hub.Links.Should().HaveCount(3, "three attempts in total");
        rig.Observed.Should().NotContain(o => o.State == DeviceState.Connected);
        rig.Device.DeviceState.Should().Be(DeviceState.Disconnected);
        rig.DisconnectCallbacks.Should().Be(0);
        rig.Time.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(20), "MCP gives up after at most 25 s");
    }

    [Fact]
    public async Task NoFirstAnswerOnAWorkingLink_IsAnErrorAndNotRetried()
    {
        var rig = new Rig(_ => new FakeLinkScript { AnswerFirst = false });

        var result = await rig.RunAsync(rig.ConnectAsync(TestToken));

        result.Should().Be(DeviceConnectionResult.Error);
        rig.Hub.Links.Should().ContainSingle();
        rig.Observed.Should().NotContain(o => o.State == DeviceState.Connected);
        rig.Device.DeviceState.Should().Be(DeviceState.Disconnected);
        rig.Hub.Links[0].Writes.Count(w => w == "T041AABBW").Should().BeGreaterThan(1, "the request is repeated while the link is up");
        rig.Time.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task NoFirstAnswer_IsGivenUpAfterAbout2SecondsWith20Attempts()
    {
        var rig = new Rig(_ => new FakeLinkScript { AnswerFirst = false });

        var result = await rig.RunAsync(rig.ConnectAsync(TestToken));

        result.Should().Be(DeviceConnectionResult.Error);
        rig.Hub.Links[0].Writes.Count(w => w == "T041AABBW").Should().Be(20, "20 attempts x 100 ms");
        rig.Time.Elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(1900)).And.BeLessThanOrEqualTo(TimeSpan.FromMilliseconds(2200));
    }

    [Fact]
    public async Task LaterRequestWithoutAnswer_IsGivenUpAfterAbout800MillisecondsWith8Attempts()
    {
        var rig = new Rig(_ => new FakeLinkScript { AnswerLater = false });

        var result = await rig.RunAsync(rig.ConnectAsync(TestToken));

        result.Should().Be(DeviceConnectionResult.Ok);
        rig.Hub.Links[0].Writes.Count(w => w == "T00EW").Should().Be(8, "8 attempts x 100 ms");
    }

    [Fact]
    public async Task FirstRequestAnsweredAfter60Milliseconds_IsSentOnlyOnce()
    {
        // the module answers after about 60 ms, which must be before the first resend
        var rig = new Rig(_ => new FakeLinkScript { AnswerFirst = false });

        var connect = rig.ConnectAsync(TestToken);
        await Rig.WaitUntilAsync(() => rig.Time.ActiveTimerCount > 0 && rig.Hub.Links.Count == 1 && rig.Hub.Links[0].Writes.Contains("T041AABBW"));
        rig.Time.Advance(TimeSpan.FromMilliseconds(60));
        rig.Hub.Links[0].RaiseNotification("T01711W");

        // the clock stays still until the connect went on to the next request, so the answer is processed first
        await Rig.WaitUntilAsync(() => rig.Hub.Links[0].Writes.Contains("T00EW"));
        (await rig.RunAsync(connect)).Should().Be(DeviceConnectionResult.Ok);
        rig.Hub.Links[0].Writes.Count(w => w == "T041AABBW").Should().Be(1, "the answer came before the 100 ms resend");
    }

    [Fact]
    public async Task LaterRequestWithoutAnswer_StaysConnected()
    {
        var rig = new Rig(_ => new FakeLinkScript { AnswerLater = false });

        var result = await rig.RunAsync(rig.ConnectAsync(TestToken));

        result.Should().Be(DeviceConnectionResult.Ok);
        rig.Device.DeviceState.Should().Be(DeviceState.Connected);
        rig.Hub.Links.Should().ContainSingle();
    }

    [Fact]
    public async Task DeviceNotThere_IsAnErrorWithoutRetry()
    {
        var rig = new Rig(_ => Healthy);
        rig.Hub.DeviceUnknown = true;

        var result = await rig.RunAsync(rig.ConnectAsync(TestToken));

        result.Should().Be(DeviceConnectionResult.Error);
        rig.Time.Elapsed.Should().Be(TimeSpan.Zero, "no pause: a missing module must not take three times as long");
    }

    [Fact]
    public async Task SlowConnectFailureOnThePlatform_IsAnErrorWithoutRetry()
    {
        // a hub that is not there: the platform needs several seconds (Windows 8 s) before it gives up
        var rig = new Rig(_ => new FakeLinkScript { NoServices = true, ConnectDuration = TimeSpan.FromSeconds(8) });

        var result = await rig.RunAsync(rig.ConnectAsync(TestToken));

        result.Should().Be(DeviceConnectionResult.Error);
        rig.Hub.Links.Should().ContainSingle();
        rig.Time.Elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(8)).And.BeLessThan(TimeSpan.FromSeconds(9), "no pause and no second attempt");
    }

    /// <summary>
    /// A connect that fails inside the platform: it takes <paramref name="duration"/> and returns no services
    /// (or throws), without a disconnect callback. This is how the platforms report a link that is lost early.
    /// </summary>
    private static FakeLinkScript EarlyFailure(double seconds = 0.2, bool throws = false)
        => new() { NoServices = !throws, ThrowOnConnect = throws, ConnectDuration = TimeSpan.FromSeconds(seconds) };

    [Fact]
    public async Task EarlyConnectFailureWithoutCallback_SecondAttemptSucceeds()
    {
        var rig = new Rig(i => i == 0 ? EarlyFailure() : Healthy);

        var result = await rig.RunAsync(rig.ConnectAsync(TestToken));

        result.Should().Be(DeviceConnectionResult.Ok);
        rig.Device.DeviceState.Should().Be(DeviceState.Connected);
        rig.Hub.Links.Should().HaveCount(2);
        rig.Hub.Links[0].Writes.Should().BeEmpty();
        rig.Observed.Should().NotContain(o => o.State == DeviceState.Connected, "the UI never sees 'Connected' for the dead attempt");
        rig.DisconnectCallbacks.Should().Be(0, "the failed attempt was retried, the caller must not hear about it");
    }

    [Fact]
    public async Task EarlyConnectFailureTwice_ThirdAttemptSucceeds()
    {
        var rig = new Rig(i => i < 2 ? EarlyFailure() : Healthy);

        var result = await rig.RunAsync(rig.ConnectAsync(TestToken));

        result.Should().Be(DeviceConnectionResult.Ok);
        rig.Device.DeviceState.Should().Be(DeviceState.Connected);
        rig.Hub.Links.Should().HaveCount(3);
        rig.DisconnectCallbacks.Should().Be(0);
    }

    [Fact]
    public async Task EarlyConnectFailureOnEveryAttempt_GivesUpAfterThreeAttempts()
    {
        var rig = new Rig(_ => EarlyFailure());

        var result = await rig.RunAsync(rig.ConnectAsync(TestToken));

        result.Should().Be(DeviceConnectionResult.Error);
        rig.Hub.Links.Should().HaveCount(3, "three attempts in total");
        rig.Device.DeviceState.Should().Be(DeviceState.Disconnected);
        rig.Observed.Should().NotContain(o => o.State == DeviceState.Connected);
        rig.DisconnectCallbacks.Should().Be(0);
        rig.Time.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "3 x 0.2 s plus two pauses of 0.5 s, far below the 25 s of MCP");
    }

    [Fact]
    public async Task EarlyConnectFailureByException_IsRetried()
    {
        // the shape of a failed BlueZ connect: the platform call throws instead of returning null
        var rig = new Rig(i => i == 0 ? EarlyFailure(throws: true) : Healthy);

        var result = await rig.RunAsync(rig.ConnectAsync(TestToken));

        result.Should().Be(DeviceConnectionResult.Ok);
        rig.Hub.Links.Should().HaveCount(2);
    }

    [Fact]
    public async Task ConnectFailureJustBelowTheLimit_IsRetried()
    {
        var rig = new Rig(i => i == 0 ? EarlyFailure(2.5) : Healthy);

        (await rig.RunAsync(rig.ConnectAsync(TestToken))).Should().Be(DeviceConnectionResult.Ok);
        rig.Hub.Links.Should().HaveCount(2);
    }

    [Fact]
    public async Task ConnectFailureJustAboveTheLimit_IsNotRetried()
    {
        var rig = new Rig(i => i == 0 ? EarlyFailure(3.5) : Healthy);

        (await rig.RunAsync(rig.ConnectAsync(TestToken))).Should().Be(DeviceConnectionResult.Error);
        rig.Hub.Links.Should().ContainSingle();
    }

    [Fact]
    public async Task EarlyConnectFailureWithBluetoothOff_IsNotRetried()
    {
        var rig = new Rig(i => i == 0 ? EarlyFailure() : Healthy);
        rig.Hub.BluetoothOn = false;

        var result = await rig.RunAsync(rig.ConnectAsync(TestToken));

        result.Should().Be(DeviceConnectionResult.Error);
        rig.Hub.Links.Should().ContainSingle();
        rig.Time.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1), "no pause when Bluetooth is off");
    }

    [Fact]
    public async Task CancelDuringThePauseAfterAnEarlyFailure_StopsAtOnce()
    {
        var rig = new Rig(_ => new FakeLinkScript { NoServices = true });
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestToken);

        var connect = rig.ConnectAsync(cts.Token);

        // the clock is NOT moved: the connect is parked in the pause as soon as the first attempt is over
        await Rig.WaitUntilAsync(() => rig.Time.ActiveTimerCount > 0);
        cts.Cancel();

        (await Rig.ResultAsync(connect)).Should().Be(DeviceConnectionResult.Canceled);
        rig.Hub.Links.Should().ContainSingle("no new attempt after the cancel");
        rig.Device.DeviceState.Should().Be(DeviceState.Disconnected);
        rig.DisconnectCallbacks.Should().Be(0);
    }

    [Fact]
    public async Task DisconnectDuringThePauseAfterAnEarlyFailure_MakesNoNewAttempt()
    {
        var rig = new Rig(_ => new FakeLinkScript { NoServices = true });

        var connect = rig.ConnectAsync(TestToken);
        await Rig.WaitUntilAsync(() => rig.Time.ActiveTimerCount > 0);

        await Rig.CompletesAsync(rig.Device.DisconnectAsync());

        (await Rig.ResultAsync(connect)).Should().Be(DeviceConnectionResult.Canceled);
        rig.Time.Advance(TimeSpan.FromSeconds(5));
        await Task.Delay(50, TestToken);
        rig.Hub.Links.Should().ContainSingle("a disconnect must not be followed by a new attempt");
        rig.Device.DeviceState.Should().Be(DeviceState.Disconnected);
        rig.DisconnectCallbacks.Should().Be(0);
    }

    [Fact]
    public async Task LossAfterASuccessfulConnect_IsNotRetried()
    {
        var rig = new Rig(_ => Healthy);
        (await rig.RunAsync(rig.ConnectAsync(TestToken))).Should().Be(DeviceConnectionResult.Ok);

        rig.Hub.Links[0].LoseLink();
        await Rig.WaitUntilAsync(() => rig.DisconnectCallbacks == 1);
        rig.Time.Advance(TimeSpan.FromSeconds(5));
        await Task.Delay(50, TestToken);

        rig.Hub.Links.Should().ContainSingle("a lost established connection is reported, not reconnected");
    }

    [Fact]
    public async Task LateDisconnectCallbackOfAnEarlyFailedAttempt_DoesNotKillTheNextAttempt()
    {
        var rig = new Rig(i => i == 0 ? EarlyFailure() : Healthy);
        (await rig.RunAsync(rig.ConnectAsync(TestToken))).Should().Be(DeviceConnectionResult.Ok);

        // the platform raises the callback of the dead link after the second attempt is up
        rig.Hub.Links[0].RaiseLateDisconnectCallback();
        await Task.Delay(200, TestToken);

        rig.Device.DeviceState.Should().Be(DeviceState.Connected);
        rig.Hub.Links[1].DisconnectCalls.Should().Be(0);
        rig.DisconnectCallbacks.Should().Be(0);
    }

    [Fact]
    public async Task LateDisconnectCallbackAfterGivingUp_LeavesTheFinalStateAlone()
    {
        var rig = new Rig(_ => EarlyFailure());
        (await rig.RunAsync(rig.ConnectAsync(TestToken))).Should().Be(DeviceConnectionResult.Error);

        foreach (var link in rig.Hub.Links)
        {
            link.RaiseLateDisconnectCallback();
        }

        await Task.Delay(200, TestToken);

        rig.Device.DeviceState.Should().Be(DeviceState.Disconnected);
        rig.DisconnectCallbacks.Should().Be(0);
    }

    [Fact]
    public async Task CancelDuringThePauseBeforeTheRetry_StopsAtOnce()
    {
        var rig = new Rig(_ => new FakeLinkScript { LoseOnConnect = true });
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestToken);

        var connect = rig.ConnectAsync(cts.Token);

        // the clock is NOT moved: the connect is parked in the pause as soon as the first attempt is over
        await Rig.WaitUntilAsync(() => rig.Time.ActiveTimerCount > 0);
        rig.Hub.Links.Should().ContainSingle();
        cts.Cancel();

        (await Rig.ResultAsync(connect)).Should().Be(DeviceConnectionResult.Canceled);
        rig.Hub.Links.Should().ContainSingle("no new attempt after the cancel");
        rig.Device.DeviceState.Should().Be(DeviceState.Disconnected);
        rig.Time.Elapsed.Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public async Task DisconnectDuringThePauseBeforeTheRetry_StopsTheLoopAndMakesNoNewAttempt()
    {
        var rig = new Rig(_ => new FakeLinkScript { LoseOnConnect = true });

        var connect = rig.ConnectAsync(TestToken);

        // the clock is NOT moved: the connect is parked in the pause as soon as the first attempt is over
        await Rig.WaitUntilAsync(() => rig.Time.ActiveTimerCount > 0);
        rig.Hub.Links.Should().ContainSingle();

        await Rig.CompletesAsync(rig.Device.DisconnectAsync());

        (await Rig.ResultAsync(connect)).Should().Be(DeviceConnectionResult.Canceled);

        // even when the pause time passes there is no further attempt
        rig.Time.Advance(TimeSpan.FromSeconds(5));
        await Task.Delay(50, TestToken);
        rig.Hub.Links.Should().ContainSingle("a disconnect must not be followed by a new attempt");
        rig.Device.DeviceState.Should().Be(DeviceState.Disconnected);
        rig.DisconnectCallbacks.Should().Be(0);
    }

    [Fact]
    public async Task DisconnectDuringAnAttemptThatLosesItsLink_DoesNotRetry()
    {
        var rig = new Rig(i => i == 0 ? new FakeLinkScript { HoldConnect = true, LoseOnConnect = true } : Healthy);

        var connect = rig.ConnectAsync(TestToken);
        await Rig.WaitUntilAsync(() => rig.Hub.Links.Count == 1 && rig.Hub.Links[0].ConnectHeld);
        var disconnect = rig.Device.DisconnectAsync();
        rig.Hub.Links[0].ReleaseConnect();

        (await rig.RunAsync(connect)).Should().Be(DeviceConnectionResult.Canceled);
        await Rig.CompletesAsync(disconnect);
        rig.Hub.Links.Should().ContainSingle("the disconnect stops the retries");
    }

    [Fact]
    public async Task ADisconnectWithoutARunningConnect_DoesNotAffectTheNextConnect()
    {
        var rig = new Rig(_ => Healthy);

        await Rig.CompletesAsync(rig.Device.DisconnectAsync());

        (await rig.RunAsync(rig.ConnectAsync(TestToken))).Should().Be(DeviceConnectionResult.Ok);
    }

    [Fact]
    public async Task CancelDuringTheSetup_IsCanceledAndNotRetried()
    {
        var rig = new Rig(_ => new FakeLinkScript { AnswerLater = false });
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestToken);

        var connect = rig.ConnectAsync(cts.Token);

        // wait (without moving the clock) until the setup waits for the answer of the second request
        await Rig.WaitUntilAsync(() => rig.Hub.Links.Count == 1 && rig.Hub.Links[0].Writes.Contains("T00EW"));
        cts.Cancel();

        (await Rig.ResultAsync(connect)).Should().Be(DeviceConnectionResult.Canceled);
        rig.Hub.Links.Should().ContainSingle();
        rig.Device.DeviceState.Should().Be(DeviceState.Disconnected);
        rig.Observed.Should().NotContain(o => o.State == DeviceState.Connected);
    }

    [Fact]
    public async Task LateDisconnectCallbackOfTheFirstAttempt_DoesNotKillTheSecondAttempt()
    {
        var rig = new Rig(i => i == 0 ? new FakeLinkScript { LoseOnConnect = true } : Healthy);
        (await rig.RunAsync(rig.ConnectAsync(TestToken))).Should().Be(DeviceConnectionResult.Ok);

        // the platform raises the old callback again after the second attempt is up
        rig.Hub.Links[0].RaiseLateDisconnectCallback();
        await Task.Delay(200, TestToken);

        rig.Device.DeviceState.Should().Be(DeviceState.Connected);
        rig.Hub.Links[1].DisconnectCalls.Should().Be(0);
        rig.DisconnectCallbacks.Should().Be(0);
    }

    [Fact]
    public async Task RealLossAfterTheConnectWasReported_StillReachesTheCaller()
    {
        var rig = new Rig(_ => Healthy);
        (await rig.RunAsync(rig.ConnectAsync(TestToken))).Should().Be(DeviceConnectionResult.Ok);

        rig.Hub.Links[0].LoseLink();

        await Rig.WaitUntilAsync(() => rig.Device.DeviceState == DeviceState.Disconnected && rig.DisconnectCallbacks == 1);
    }

    [Fact]
    public async Task FirstOutputAfterARetry_IsTheAllZeroSpeedMessage()
    {
        var rig = new Rig(i => i == 0 ? new FakeLinkScript { LoseOnFirstWrite = true } : Healthy);

        var result = await rig.RunAsync(rig.ConnectAsync(TestToken, startOutput: true));
        result.Should().Be(DeviceConnectionResult.Ok);

        var first = await rig.Hub.Links[1].FirstSpeedMessage.WaitAsync(TimeSpan.FromSeconds(30), TestToken);

        // 4 channels, each one flag digit and "0000" speed
        first.Should().MatchRegex(@"^T144(.0000){4}W$");
        rig.Hub.Links[0].Writes.Should().NotContain(w => w.StartsWith("T144"), "the lost attempt never moved anything");
    }

    // ------------------------------------------------------------------------------------------
    // one connect call at a time
    // ------------------------------------------------------------------------------------------

    [Fact]
    public async Task SecondConnectWhileTheFirstLooksUpTheDevice_IsRejectedAndALaterRealLossIsReported()
    {
        // the reproduced scenario: two connects, then a real link loss must still reach the device and the caller
        var gate = new TaskCompletionSource();
        var rig = new Rig(_ => Healthy);
        rig.Hub.GetKnownGate = gate;

        var first = rig.ConnectAsync(TestToken);
        await Rig.WaitUntilAsync(() => rig.Hub.GetKnownCalls == 1);

        var second = rig.ConnectAsync(TestToken);

        (await Rig.ResultAsync(second)).Should().Be(DeviceConnectionResult.Error, "a connect is running already");
        rig.Hub.GetKnownCalls.Should().Be(1, "the second call must not start anything");

        gate.SetResult();
        (await rig.RunAsync(first)).Should().Be(DeviceConnectionResult.Ok);
        rig.Hub.Links.Should().ContainSingle();

        rig.Hub.Links[0].LoseLink();

        await Rig.WaitUntilAsync(() => rig.Device.DeviceState == DeviceState.Disconnected && rig.DisconnectCallbacks == 1);
    }

    [Fact]
    public async Task SecondConnectDuringThePauseBetweenTheAttempts_IsRejected()
    {
        var rig = new Rig(i => i == 0 ? new FakeLinkScript { LoseOnConnect = true } : Healthy);

        var first = rig.ConnectAsync(TestToken);

        // the first connect is parked in the 500 ms pause (the clock is not moved), the device state is Disconnected
        await Rig.WaitUntilAsync(() => rig.Time.ActiveTimerCount > 0);
        rig.Device.DeviceState.Should().Be(DeviceState.Disconnected);

        var second = rig.ConnectAsync(TestToken);

        (await Rig.ResultAsync(second)).Should().Be(DeviceConnectionResult.Error);
        rig.Hub.Links.Should().ContainSingle("the second call must not connect");

        (await rig.RunAsync(first)).Should().Be(DeviceConnectionResult.Ok);
        rig.Hub.Links.Should().HaveCount(2);
        rig.Hub.Links[1].LoseLink();
        await Rig.WaitUntilAsync(() => rig.Device.DeviceState == DeviceState.Disconnected && rig.DisconnectCallbacks == 1);
    }

    [Fact]
    public async Task ConnectWhileConnected_IsRejectedAndLeavesTheConnectionAlone()
    {
        var rig = new Rig(_ => Healthy);
        (await rig.RunAsync(rig.ConnectAsync(TestToken))).Should().Be(DeviceConnectionResult.Ok);

        (await rig.RunAsync(rig.ConnectAsync(TestToken))).Should().Be(DeviceConnectionResult.Error);

        rig.Device.DeviceState.Should().Be(DeviceState.Connected);
        rig.Hub.Links.Should().ContainSingle();
        rig.Hub.Links[0].LoseLink();
        await Rig.WaitUntilAsync(() => rig.Device.DeviceState == DeviceState.Disconnected && rig.DisconnectCallbacks == 1);
    }

    [Fact]
    public async Task ConnectIsPossibleAgain_AfterAFailedConnect()
    {
        // a slow failure (hub not there) is an error without retry
        var rig = new Rig(i => i == 0 ? EarlyFailure(8) : Healthy);

        (await rig.RunAsync(rig.ConnectAsync(TestToken))).Should().Be(DeviceConnectionResult.Error);
        (await rig.RunAsync(rig.ConnectAsync(TestToken))).Should().Be(DeviceConnectionResult.Ok);

        rig.Device.DeviceState.Should().Be(DeviceState.Connected);
    }

    [Fact]
    public async Task ConnectIsPossibleAgain_AfterAnExceptionInTheDeviceLookup()
    {
        var rig = new Rig(_ => Healthy);
        rig.Hub.ThrowOnNextGetKnown = true;

        (await rig.RunAsync(rig.ConnectAsync(TestToken))).Should().Be(DeviceConnectionResult.Error);
        (await rig.RunAsync(rig.ConnectAsync(TestToken))).Should().Be(DeviceConnectionResult.Ok);
    }

    [Fact]
    public async Task ConnectIsPossibleAgain_AfterACancelledConnect()
    {
        var rig = new Rig(i => i == 0 ? new FakeLinkScript { HoldConnect = true } : Healthy);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestToken);

        var first = rig.ConnectAsync(cts.Token);
        await Rig.WaitUntilAsync(() => rig.Hub.Links.Count == 1 && rig.Hub.Links[0].ConnectHeld);
        cts.Cancel();
        (await Rig.ResultAsync(first)).Should().Be(DeviceConnectionResult.Canceled);

        (await rig.RunAsync(rig.ConnectAsync(TestToken))).Should().Be(DeviceConnectionResult.Ok);
    }

    [Fact]
    public async Task ConnectIsPossibleAgain_AfterAConnectThatWasDisconnected()
    {
        var rig = new Rig(_ => Healthy);
        (await rig.RunAsync(rig.ConnectAsync(TestToken))).Should().Be(DeviceConnectionResult.Ok);
        await Rig.CompletesAsync(rig.Device.DisconnectAsync());
        rig.Device.DeviceState.Should().Be(DeviceState.Disconnected);

        (await rig.RunAsync(rig.ConnectAsync(TestToken))).Should().Be(DeviceConnectionResult.Ok);

        rig.Hub.Links.Should().HaveCount(2);
    }

    [Fact]
    public async Task ConnectWhileTheDeviceIsDisconnecting_WaitsForTheTeardownAndSucceeds()
    {
        // connection 1 is torn down (the platform disconnect is slow) when the next connect arrives
        var rig = new Rig(i => i == 0 ? new FakeLinkScript { HoldDisconnect = true } : Healthy);
        (await rig.RunAsync(rig.ConnectAsync(TestToken))).Should().Be(DeviceConnectionResult.Ok);

        var disconnect = rig.Device.DisconnectAsync();
        await Rig.WaitUntilAsync(() => rig.Hub.Links[0].DisconnectHeld);
        rig.Device.DeviceState.Should().Be(DeviceState.Disconnecting);

        var connect = rig.ConnectAsync(TestToken);
        rig.Hub.Links.Should().ContainSingle("the connect waits for the teardown");
        rig.Hub.Links[0].ReleaseDisconnect();

        (await rig.RunAsync(connect)).Should().Be(DeviceConnectionResult.Ok);
        await Rig.CompletesAsync(disconnect);
        rig.Device.DeviceState.Should().Be(DeviceState.Connected);
        rig.Hub.Links.Should().HaveCount(2);

        // the new connection has its own attempt: a real loss is reported
        rig.Hub.Links[1].LoseLink();
        await Rig.WaitUntilAsync(() => rig.Device.DeviceState == DeviceState.Disconnected && rig.DisconnectCallbacks == 1);
    }

    [Fact]
    public async Task DisconnectDuringARunningConnect_WaitsForTheConnectAndDoesNotDeadlock()
    {
        var rig = new Rig(i => i == 0 ? new FakeLinkScript { HoldConnect = true } : Healthy);

        var connect = rig.ConnectAsync(TestToken);
        await Rig.WaitUntilAsync(() => rig.Hub.Links.Count == 1 && rig.Hub.Links[0].ConnectHeld);

        // the disconnect queues up behind the running connect (it holds the base class lock)
        var disconnect = rig.Device.DisconnectAsync();
        disconnect.IsCompleted.Should().BeFalse();

        rig.Hub.Links[0].ReleaseConnect();
        (await rig.RunAsync(connect)).Should().Be(DeviceConnectionResult.Ok);
        await Rig.CompletesAsync(disconnect);

        rig.Device.DeviceState.Should().Be(DeviceState.Disconnected);
        (await rig.RunAsync(rig.ConnectAsync(TestToken))).Should().Be(DeviceConnectionResult.Ok);
    }

    // ------------------------------------------------------------------------------------------
    // time limits
    // ------------------------------------------------------------------------------------------

    [Fact]
    public async Task LinkLostAfterMoreThanTheStartLimit_IsNotRetried()
    {
        // the first attempt is slow (13 s > 12 s start limit) and then loses the link: no second attempt
        var rig = new Rig(_ => new FakeLinkScript { HoldConnect = true });

        var connect = rig.ConnectAsync(TestToken);
        await Rig.WaitUntilAsync(() => rig.Hub.Links.Count == 1 && rig.Hub.Links[0].ConnectHeld);
        rig.Time.Advance(TimeSpan.FromSeconds(13));
        rig.Hub.Links[0].LoseLink();

        (await rig.RunAsync(connect)).Should().Be(DeviceConnectionResult.Error);
        rig.Hub.Links.Should().ContainSingle("no new attempt after 12 s");
        rig.Device.DeviceState.Should().Be(DeviceState.Disconnected);
    }

    [Fact]
    public async Task RetryIsCutOffAtTheTotalLimit_AndEndsWithError()
    {
        // attempt 1 loses the link after 10 s (< 12 s, so it is retried), attempt 2 hangs in the platform connect
        var rig = new Rig(_ => new FakeLinkScript { HoldConnect = true });

        var connect = rig.ConnectAsync(TestToken);
        await Rig.WaitUntilAsync(() => rig.Hub.Links.Count == 1 && rig.Hub.Links[0].ConnectHeld);
        rig.Time.Advance(TimeSpan.FromSeconds(10));
        rig.Hub.Links[0].LoseLink();

        // the pause, then attempt 2 starts at 10.5 s and may run until 18 s
        await Rig.WaitUntilAsync(() => rig.Time.ActiveTimerCount > 0);
        rig.Time.Advance(TimeSpan.FromMilliseconds(500));
        await Rig.WaitUntilAsync(() => rig.Hub.Links.Count == 2 && rig.Hub.Links[1].ConnectHeld);

        rig.Time.Advance(TimeSpan.FromSeconds(7));
        connect.IsCompleted.Should().BeFalse("17.5 s are not over the limit yet");

        rig.Time.Advance(TimeSpan.FromSeconds(1));

        (await Rig.ResultAsync(connect)).Should().Be(DeviceConnectionResult.Error, "the cut-off is an error, not a cancel");
        rig.Hub.Links.Should().HaveCount(2);
        rig.Device.DeviceState.Should().Be(DeviceState.Disconnected);
        rig.DisconnectCallbacks.Should().Be(0);
    }

    // ------------------------------------------------------------------------------------------
    // cancellation in the other phases
    // ------------------------------------------------------------------------------------------

    [Fact]
    public async Task CancelDuringTheFirstAnswerWait_IsCanceledAtOnce()
    {
        var rig = new Rig(_ => new FakeLinkScript { AnswerFirst = false });
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestToken);

        var connect = rig.ConnectAsync(cts.Token);

        // parked in the 100 ms wait after the first request (the clock is not moved)
        await Rig.WaitUntilAsync(() => rig.Hub.Links.Count == 1 && rig.Hub.Links[0].Writes.Contains("T041AABBW"));
        cts.Cancel();

        (await Rig.ResultAsync(connect)).Should().Be(DeviceConnectionResult.Canceled);
        rig.Hub.Links.Should().ContainSingle();
        rig.Device.DeviceState.Should().Be(DeviceState.Disconnected);
        rig.Time.Elapsed.Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public async Task CancelDuringTheServiceDiscovery_IsCanceledAtOnce()
    {
        var rig = new Rig(_ => new FakeLinkScript { HoldConnect = true });
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestToken);

        var connect = rig.ConnectAsync(cts.Token);
        await Rig.WaitUntilAsync(() => rig.Hub.Links.Count == 1 && rig.Hub.Links[0].ConnectHeld);
        cts.Cancel();

        (await Rig.ResultAsync(connect)).Should().Be(DeviceConnectionResult.Canceled);
        rig.Hub.Links.Should().ContainSingle();
        rig.Hub.Links[0].DisconnectCalls.Should().Be(1);
        rig.Device.DeviceState.Should().Be(DeviceState.Disconnected);
    }

    [Fact]
    public async Task CancelDuringTheSetupOfTheSecondAttempt_IsCanceledAndNotRetriedAgain()
    {
        var rig = new Rig(i => i == 0 ? new FakeLinkScript { LoseOnConnect = true } : new FakeLinkScript { HoldConnect = true });
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestToken);

        var connect = rig.ConnectAsync(cts.Token);
        await Rig.WaitUntilAsync(() => rig.Time.ActiveTimerCount > 0);
        rig.Time.Advance(TimeSpan.FromMilliseconds(500));
        await Rig.WaitUntilAsync(() => rig.Hub.Links.Count == 2 && rig.Hub.Links[1].ConnectHeld);
        cts.Cancel();

        (await Rig.ResultAsync(connect)).Should().Be(DeviceConnectionResult.Canceled);
        rig.Hub.Links.Should().HaveCount(2);
        rig.Device.DeviceState.Should().Be(DeviceState.Disconnected);
    }

    // ------------------------------------------------------------------------------------------
    // late callbacks of old attempts
    // ------------------------------------------------------------------------------------------

    [Fact]
    public async Task LateNotificationOfTheLostAttempt_DoesNotAnswerTheSecondAttempt()
    {
        // attempt 2 talks to a silent module; a late "ready" of the dead attempt 1 must not make it connected
        var rig = new Rig(i => i == 0 ? new FakeLinkScript { LoseOnConnect = true } : new FakeLinkScript { AnswerFirst = false });

        var connect = rig.ConnectAsync(TestToken);
        await Rig.WaitUntilAsync(() => rig.Time.ActiveTimerCount > 0);
        rig.Time.Advance(TimeSpan.FromMilliseconds(500));
        await Rig.WaitUntilAsync(() => rig.Hub.Links.Count == 2 && rig.Hub.Links[1].Writes.Contains("T041AABBW"));

        rig.Hub.Links[0].RaiseNotification("T01711W");

        (await rig.RunAsync(connect)).Should().Be(DeviceConnectionResult.Error);
        rig.Device.DeviceState.Should().Be(DeviceState.Disconnected);
    }

    [Fact]
    public async Task LateDisconnectCallbackOfAnEarlierConnection_DoesNotKillTheNextConnect()
    {
        // connection 1 was disconnected by the user and is not retired; the platform raises its callback again
        // while connection 2 is being set up
        var rig = new Rig(i => i == 1 ? new FakeLinkScript { HoldConnect = true } : Healthy);
        (await rig.RunAsync(rig.ConnectAsync(TestToken))).Should().Be(DeviceConnectionResult.Ok);
        await Rig.CompletesAsync(rig.Device.DisconnectAsync());

        var connect = rig.ConnectAsync(TestToken);
        await Rig.WaitUntilAsync(() => rig.Hub.Links.Count == 2 && rig.Hub.Links[1].ConnectHeld);
        rig.Hub.Links[0].RaiseLateDisconnectCallback();
        rig.Hub.Links[1].ReleaseConnect();
        (await rig.RunAsync(connect)).Should().Be(DeviceConnectionResult.Ok);
        await Task.Delay(200, TestToken);

        rig.Device.DeviceState.Should().Be(DeviceState.Connected);
        rig.DisconnectCallbacks.Should().Be(0);
    }

    // ------------------------------------------------------------------------------------------
    // the guard layer on its own (what reaches BluetoothDevice and what does not)
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// A guarded link with counters of what reaches the "BluetoothDevice" side.
    /// </summary>
    private sealed class GuardRig
    {
        public GuardRig()
        {
            Link = new FakeMkh4Link(new FakeLinkScript(), new FakeMkh4Hub(_ => new FakeLinkScript()), 0);
            Guard = new MKControlPlusLinkGuard();
            Attempt = Guard.BeginAttempt(TestToken, null, TimeProvider.System);
        }

        public FakeMkh4Link Link { get; }

        public MKControlPlusLinkGuard Guard { get; }

        public MKControlPlusConnectAttempt Attempt { get; }

        public int Disconnects;

        public int Notifications;

        /// <summary>
        /// Connects the guarded device the way BluetoothDevice does (the attempt is the current one at that time).
        /// </summary>
        public async Task ConnectAsync()
        {
            var guarded = new MKControlPlusGuardedBleDevice(Link, Guard);
            await guarded.ConnectAndDiscoverServicesAsync(
                false,
                (_, _) => Interlocked.Increment(ref Notifications),
                _ => Interlocked.Increment(ref Disconnects),
                TestToken);
        }
    }

    [Fact]
    public async Task Guard_LossDuringTheSetup_IsRecordedButNotForwarded()
    {
        var rig = new GuardRig();
        await rig.ConnectAsync();

        rig.Link.LoseLink();

        rig.Attempt.LinkLost.Should().BeTrue();
        rig.Disconnects.Should().Be(0, "a loss during the setup is handled by the retry, not by BluetoothDevice");
        rig.Attempt.TryEstablish().Should().BeFalse("an attempt with a lost link cannot become established");
    }

    [Fact]
    public async Task Guard_LossOfAnEstablishedConnection_IsForwarded()
    {
        var rig = new GuardRig();
        await rig.ConnectAsync();
        rig.Attempt.TryEstablish().Should().BeTrue();

        rig.Link.LoseLink();

        rig.Disconnects.Should().Be(1);
    }

    [Fact]
    public async Task Guard_LossOfARetiredAttempt_IsNotForwarded()
    {
        var rig = new GuardRig();
        await rig.ConnectAsync();
        rig.Attempt.TryEstablish();
        rig.Attempt.Retire();

        rig.Link.LoseLink();

        rig.Disconnects.Should().Be(0);
    }

    [Fact]
    public async Task Guard_LossOfAnEstablishedButOutdatedAttempt_IsNotForwarded()
    {
        var rig = new GuardRig();
        await rig.ConnectAsync();
        rig.Attempt.TryEstablish();

        // a newer connect call began, the platform now repeats the callback of the old connection
        rig.Guard.BeginAttempt(TestToken, null, TimeProvider.System);
        rig.Link.LoseLink();

        rig.Disconnects.Should().Be(0);
    }

    [Fact]
    public async Task Guard_NotificationsAreForwardedUntilTheAttemptIsRetired()
    {
        var rig = new GuardRig();
        await rig.ConnectAsync();

        rig.Link.RaiseNotification("T01711W");
        rig.Notifications.Should().Be(1);

        rig.Attempt.Retire();
        rig.Link.RaiseNotification("T01711W");
        rig.Notifications.Should().Be(1, "late notifications of a given up attempt are dropped");
    }
}
