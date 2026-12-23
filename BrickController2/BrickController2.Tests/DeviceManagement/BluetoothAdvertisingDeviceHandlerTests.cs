using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.PlatformServices.BluetoothLE;
using FluentAssertions;
using Moq;
using Xunit;

namespace BrickController2.Tests.DeviceManagement;

/// <summary>
/// Tests of the output loop of <see cref="BluetoothAdvertisingDeviceHandler"/>: update pacing,
/// "latest value wins" and shutdown behaviour.
/// </summary>
public class BluetoothAdvertisingDeviceHandlerTests
{
    private const ushort ManufacturerId = 0xFFF0;

    /// <summary>
    /// Fake advertiser that does NOT override <see cref="IBluetoothLEAdvertiserDevice.MinUpdateInterval"/>,
    /// so it exercises the default interface member.
    /// </summary>
    private class DefaultPacingAdvertiser : IBluetoothLEAdvertiserDevice
    {
        private readonly object _lock = new();
        private int _inFlight;

        /// <summary>all payloads handed over by UpdateAdvertisedDataAsync, with the time of the call</summary>
        public List<(byte[] Data, DateTime Time)> Updates { get; } = new();

        /// <summary>true if two update calls were ever running at the same time</summary>
        public bool OverlapDetected { get; private set; }

        /// <summary>number of StopAdvertiseAsync calls</summary>
        public int StopCount { get; private set; }

        /// <summary>time of the last StopAdvertiseAsync call</summary>
        public DateTime StopTime { get; private set; }

        /// <summary>duration of one update call (simulated platform callback time)</summary>
        public TimeSpan UpdateDuration { get; set; } = TimeSpan.FromMilliseconds(2);

        /// <summary>number of the update call (1 based) that throws, 0 = never</summary>
        public int ThrowOnUpdateNumber { get; set; }

        /// <summary>number of the update call (1 based) that never completes, 0 = never</summary>
        public int HangOnUpdateNumber { get; set; }

        public Task StartAdvertiseAsync(AdvertisingInterval advertisingIterval, TxPowerLevel txPowerLevel, ushort manufacturerId, byte[] rawData)
            => Task.CompletedTask;

        public Task StopAdvertiseAsync()
        {
            StopCount++;
            StopTime = DateTime.UtcNow;
            return Task.CompletedTask;
        }

        public async Task UpdateAdvertisedDataAsync(ushort manufacturerId, byte[] rawData)
        {
            if (Interlocked.Increment(ref _inFlight) > 1)
            {
                OverlapDetected = true;
            }

            int number;
            lock (_lock)
            {
                Updates.Add((rawData, DateTime.UtcNow));
                number = Updates.Count;
            }

            try
            {
                if (number == ThrowOnUpdateNumber)
                {
                    throw new InvalidOperationException("update failed");
                }

                if (number == HangOnUpdateNumber)
                {
                    await new TaskCompletionSource().Task;
                }

                // simulate the callback time of the platform
                await Task.Delay(UpdateDuration);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        /// <summary>durations the handler asked for with KeepOnAirAsync</summary>
        public List<TimeSpan> KeepOnAirRequests { get; } = new();

        /// <summary>true = behaves like the advertising shaper of Android, which knows the real time on air</summary>
        public bool TracksTimeOnAir { get; set; }

        /// <summary>a tracking advertiser reports that the telegram has been on air long enough already</summary>
        public bool OnAirLongEnough { get; set; }

        /// <summary>remembers the request and waits like the default implementation (or not at all if on air long enough)</summary>
        public Task KeepOnAirAsync(TimeSpan duration)
        {
            lock (_lock)
            {
                KeepOnAirRequests.Add(duration);
            }

            return TracksTimeOnAir && OnAirLongEnough ? Task.CompletedTask : Task.Delay(duration);
        }

        public void Dispose() { }
    }

    /// <summary>fake advertiser with an own, configurable pacing</summary>
    private class FastAdvertiser(TimeSpan interval) : DefaultPacingAdvertiser, IBluetoothLEAdvertiserDevice
    {
        TimeSpan IBluetoothLEAdvertiserDevice.MinUpdateInterval => interval;
    }

    /// <summary>creates a handler whose telegram is the current value of <paramref name="value"/></summary>
    private static (BluetoothAdvertisingDeviceHandler Handler, BluetoothAdvertisingDevice Device) CreateHandler(
        IBluetoothLEAdvertiserDevice advertiser, int[] value)
    {
        var bleService = new Mock<IBluetoothLEService>();
        bleService.Setup(x => x.CreateBluetoothLEAdvertiserDevice()).Returns(advertiser);

        var handler = new BluetoothAdvertisingDeviceHandler(
            bleService.Object,
            ManufacturerId,
            (bool connect, out byte[] data) =>
            {
                data = new[] { (byte)Volatile.Read(ref value[0]) };
                return true;
            },
            TimeSpan.FromHours(1));

        // the handler only uses the device as a list key, a mock without behaviour is enough
        var device = new Mock<BluetoothAdvertisingDevice>(
            "test", "address", new Mock<IDeviceRepository>().Object, bleService.Object).Object;

        return (handler, device);
    }

    /// <summary>waits (polling) until <paramref name="condition"/> holds or the timeout expires</summary>
    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < until)
        {
            await Task.Delay(5);
        }
    }

    [Fact]
    public void DefaultInterface_WithoutOverride_Is100Milliseconds()
    {
        IBluetoothLEAdvertiserDevice advertiser = new DefaultPacingAdvertiser();

        advertiser.MinUpdateInterval.Should().Be(TimeSpan.FromMilliseconds(100));
    }

    [Fact]
    public async Task Loop_WithDefaultPacing_KeepsAbout100MillisecondsBetweenUpdates()
    {
        var advertiser = new DefaultPacingAdvertiser();
        var value = new[] { 1 };
        var (handler, device) = CreateHandler(advertiser, value);

        await handler.TryConnectAsync(device);
        await handler.StartOutputTaskAsync(device);

        // first update happens at once; a change must wait for the 100 ms pacing
        await WaitUntilAsync(() => advertiser.Updates.Count >= 1);
        Volatile.Write(ref value[0], 2);
        handler.NotifyDataChanged();
        await WaitUntilAsync(() => advertiser.Updates.Count >= 2);

        await handler.StopOutputTaskAsync(device);

        advertiser.Updates.Count.Should().BeGreaterThanOrEqualTo(2);
        var gap = advertiser.Updates[1].Time - advertiser.Updates[0].Time;
        gap.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(90));
    }

    [Fact]
    public async Task Loop_WithShortPacing_HandsOverChangeQuickly()
    {
        var advertiser = new FastAdvertiser(TimeSpan.FromMilliseconds(10));
        var value = new[] { 1 };
        var (handler, device) = CreateHandler(advertiser, value);

        await handler.TryConnectAsync(device);
        await handler.StartOutputTaskAsync(device);

        await WaitUntilAsync(() => advertiser.Updates.Count >= 1);
        Volatile.Write(ref value[0], 2);
        handler.NotifyDataChanged();
        await WaitUntilAsync(() => advertiser.Updates.Count >= 2);

        await handler.StopOutputTaskAsync(device);

        var gap = advertiser.Updates[1].Time - advertiser.Updates[0].Time;
        gap.Should().BeLessThan(TimeSpan.FromMilliseconds(80));
    }

    [Fact]
    public async Task Loop_BurstOfChanges_LastValueWinsWithoutOverlappingUpdates()
    {
        var advertiser = new FastAdvertiser(TimeSpan.FromMilliseconds(10));
        var value = new[] { 0 };
        var (handler, device) = CreateHandler(advertiser, value);

        await handler.TryConnectAsync(device);
        await handler.StartOutputTaskAsync(device);

        // 50 changes in quick succession
        for (int i = 1; i <= 50; i++)
        {
            Volatile.Write(ref value[0], i);
            handler.NotifyDataChanged();
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }

        await WaitUntilAsync(() => advertiser.Updates[^1].Data[0] == 50);
        await handler.StopOutputTaskAsync(device);

        advertiser.Updates[^1].Data[0].Should().Be(50);
        advertiser.Updates.Count.Should().BeLessThan(50 + 1);
        advertiser.OverlapDetected.Should().BeFalse();
    }

    [Fact]
    public async Task Loop_CancelledDuringPacingWait_StopsAdvertising()
    {
        // a long pacing makes sure the loop is inside the pacing wait when it is stopped
        var advertiser = new FastAdvertiser(TimeSpan.FromSeconds(30));
        var value = new[] { 1 };
        var (handler, device) = CreateHandler(advertiser, value);

        await handler.TryConnectAsync(device);
        await handler.StartOutputTaskAsync(device);
        await WaitUntilAsync(() => advertiser.Updates.Count >= 1);

        var stop = handler.StopOutputTaskAsync(device);
        var finished = await Task.WhenAny(stop, Task.Delay(3000, TestContext.Current.CancellationToken));

        finished.Should().BeSameAs(stop);
        advertiser.StopCount.Should().Be(1);
    }

    [Fact]
    public async Task Stop_PendingChange_IsSentAndHeldBeforeAdvertisingStops()
    {
        // long pacing: the loop sits in its pacing wait and never picks the change up by itself
        var advertiser = new FastAdvertiser(TimeSpan.FromSeconds(30));
        var value = new[] { 1 };
        var (handler, device) = CreateHandler(advertiser, value);
        await handler.TryConnectAsync(device);
        await handler.StartOutputTaskAsync(device);
        await WaitUntilAsync(() => advertiser.Updates.Count >= 1);

        Volatile.Write(ref value[0], 0); // the neutral value written on disconnect, without a notification
        await handler.StopOutputTaskAsync(device);

        advertiser.Updates[^1].Data[0].Should().Be(0);
        advertiser.Updates.Should().HaveCount(2);
        // the neutral telegram gets a hold of several advertising intervals on air before the sets stop
        (advertiser.StopTime - advertiser.Updates[^1].Time).Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(340));
        advertiser.StopCount.Should().Be(1);
    }

    [Fact]
    public async Task Stop_NothingPending_SendsNoExtraUpdate()
    {
        var advertiser = new FastAdvertiser(TimeSpan.FromMilliseconds(10));
        var value = new[] { 1 };
        var (handler, device) = CreateHandler(advertiser, value);
        await handler.TryConnectAsync(device);
        await handler.StartOutputTaskAsync(device);
        await WaitUntilAsync(() => advertiser.Updates.Count >= 1);

        await handler.StopOutputTaskAsync(device);

        advertiser.Updates.Should().HaveCount(1);
    }

    [Fact]
    public async Task Stop_LoopSentTheStopTelegramBeforeTheFlush_StillHoldsIt()
    {
        // the usual case on disconnect: the loop picks up the neutral telegram, the flush finds nothing pending
        var advertiser = new FastAdvertiser(TimeSpan.FromMilliseconds(10)) { TracksTimeOnAir = true };
        var value = new[] { 1 };
        var (handler, device) = CreateHandler(advertiser, value);
        await handler.TryConnectAsync(device);
        await handler.StartOutputTaskAsync(device);
        await WaitUntilAsync(() => advertiser.Updates.Count >= 1);

        Volatile.Write(ref value[0], 0);
        handler.NotifyDataChanged();
        await WaitUntilAsync(() => advertiser.Updates.Count >= 2);
        var before = DateTime.UtcNow;
        await handler.StopOutputTaskAsync(device);

        advertiser.Updates.Should().HaveCount(2, "the flush has nothing new to send");
        advertiser.KeepOnAirRequests.Should().Equal(TimeSpan.FromMilliseconds(350));
        advertiser.StopTime.Should().BeOnOrAfter(before + TimeSpan.FromMilliseconds(340));
    }

    [Fact]
    public async Task Stop_TelegramOnAirForLong_DoesNotWaitNeedlessly()
    {
        // an advertiser that tracks the time on air decides itself: here it reports "long enough"
        var advertiser = new FastAdvertiser(TimeSpan.FromMilliseconds(10)) { TracksTimeOnAir = true, OnAirLongEnough = true };
        var value = new[] { 1 };
        var (handler, device) = CreateHandler(advertiser, value);
        await handler.TryConnectAsync(device);
        await handler.StartOutputTaskAsync(device);
        await WaitUntilAsync(() => advertiser.Updates.Count >= 1);

        var before = DateTime.UtcNow;
        await handler.StopOutputTaskAsync(device);

        advertiser.KeepOnAirRequests.Should().Equal(TimeSpan.FromMilliseconds(350));
        (advertiser.StopTime - before).Should().BeLessThan(TimeSpan.FromMilliseconds(200));
    }

    [Fact]
    public async Task Stop_PlatformWithoutTracking_WaitsOnlyTheRemainingTime()
    {
        // iOS / WinUI: the time since the telegram was handed over counts
        var advertiser = new FastAdvertiser(TimeSpan.FromMilliseconds(10));
        var value = new[] { 1 };
        var (handler, device) = CreateHandler(advertiser, value);
        await handler.TryConnectAsync(device);
        await handler.StartOutputTaskAsync(device);
        await WaitUntilAsync(() => advertiser.Updates.Count >= 1);
        await Task.Delay(200, TestContext.Current.CancellationToken);

        var before = DateTime.UtcNow;
        await handler.StopOutputTaskAsync(device);

        advertiser.KeepOnAirRequests.Should().ContainSingle().Which.Should().BeLessThan(TimeSpan.FromMilliseconds(200));
        (advertiser.StopTime - before).Should().BeLessThan(TimeSpan.FromMilliseconds(250));
    }

    [Fact]
    public async Task Stop_PlatformWithoutTracking_TelegramSentLongAgo_DoesNotWaitAtAll()
    {
        var advertiser = new FastAdvertiser(TimeSpan.FromMilliseconds(10));
        var value = new[] { 1 };
        var (handler, device) = CreateHandler(advertiser, value);
        await handler.TryConnectAsync(device);
        await handler.StartOutputTaskAsync(device);
        await WaitUntilAsync(() => advertiser.Updates.Count >= 1);
        await Task.Delay(400, TestContext.Current.CancellationToken);

        var before = DateTime.UtcNow;
        await handler.StopOutputTaskAsync(device);

        advertiser.KeepOnAirRequests.Should().BeEmpty();
        (advertiser.StopTime - before).Should().BeLessThan(TimeSpan.FromMilliseconds(100));
    }

    [Fact]
    public async Task Stop_LoopInUpdateCall_FlushesLatestValueAfterwards()
    {
        var advertiser = new FastAdvertiser(TimeSpan.FromMilliseconds(10)) { UpdateDuration = TimeSpan.FromMilliseconds(150) };
        var value = new[] { 1 };
        var (handler, device) = CreateHandler(advertiser, value);
        await handler.TryConnectAsync(device);
        await handler.StartOutputTaskAsync(device);
        await WaitUntilAsync(() => advertiser.Updates.Count >= 1); // the loop is now inside the slow update call

        Volatile.Write(ref value[0], 0);
        await handler.StopOutputTaskAsync(device);

        advertiser.OverlapDetected.Should().BeFalse();
        advertiser.Updates[^1].Data[0].Should().Be(0);
        advertiser.StopCount.Should().Be(1);
    }

    [Fact]
    public async Task Stop_PendingChange_UpdatesAndHolds350Ms()
    {
        var advertiser = new FastAdvertiser(TimeSpan.FromSeconds(30)) { TracksTimeOnAir = true };
        var value = new[] { 1 };
        var (handler, device) = CreateHandler(advertiser, value);
        await handler.TryConnectAsync(device);
        await handler.StartOutputTaskAsync(device);
        await WaitUntilAsync(() => advertiser.Updates.Count >= 1);

        Volatile.Write(ref value[0], 0);
        var before = DateTime.UtcNow;
        await handler.StopOutputTaskAsync(device);

        advertiser.KeepOnAirRequests.Should().Equal(TimeSpan.FromMilliseconds(350));
        advertiser.StopTime.Should().BeOnOrAfter(before + TimeSpan.FromMilliseconds(340));
        (advertiser.StopTime - before).Should().BeLessThan(TimeSpan.FromMilliseconds(900));
    }

    [Fact]
    public async Task Stop_FlushThrows_StillStopsAndDoesNotThrow()
    {
        var advertiser = new FastAdvertiser(TimeSpan.FromSeconds(30)) { ThrowOnUpdateNumber = 2 };
        var value = new[] { 1 };
        var (handler, device) = CreateHandler(advertiser, value);
        await handler.TryConnectAsync(device);
        await handler.StartOutputTaskAsync(device);
        await WaitUntilAsync(() => advertiser.Updates.Count >= 1);

        Volatile.Write(ref value[0], 0);
        var stop = handler.StopOutputTaskAsync(device);
        await stop; // must not throw

        advertiser.StopCount.Should().Be(1);
    }

    [Fact]
    public async Task Stop_FlushHangs_IsBoundedInTime()
    {
        var advertiser = new FastAdvertiser(TimeSpan.FromSeconds(30)) { HangOnUpdateNumber = 2 };
        var value = new[] { 1 };
        var (handler, device) = CreateHandler(advertiser, value);
        await handler.TryConnectAsync(device);
        await handler.StartOutputTaskAsync(device);
        await WaitUntilAsync(() => advertiser.Updates.Count >= 1);

        Volatile.Write(ref value[0], 0);
        var stop = handler.StopOutputTaskAsync(device);
        var finished = await Task.WhenAny(stop, Task.Delay(3000, TestContext.Current.CancellationToken));

        finished.Should().BeSameAs(stop);
        advertiser.StopCount.Should().Be(1);
    }
}
