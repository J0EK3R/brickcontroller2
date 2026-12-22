using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.PlatformServices.BluetoothLE;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BrickController2.Tests.PlatformServices.BluetoothLE;

/// <summary>
/// Tests of <see cref="AdvertisingSetGroup"/> with fake advertising sets.
/// </summary>
public class AdvertisingSetGroupTests
{
    private const ushort ManufacturerId = 0xFFF0;

    /// <summary>
    /// Fake advertising set that records all calls and fails on demand.
    /// </summary>
    private class FakeSlot(List<string> log, string name) : IAdvertisingSlot
    {
        public bool StartResult { get; set; } = true;
        public bool UpdateResult { get; set; } = true;
        /// <summary>results of the next updates, consumed first; afterwards <see cref="UpdateResult"/> is used</summary>
        public Queue<bool> UpdateResults { get; } = new();
        /// <summary>called at the start of every update with the number of the call (0 based)</summary>
        public Action<int>? OnUpdate { get; set; }
        public event Action<IAdvertisingSlot>? Activated;
        /// <summary>simulates a start callback that arrives late, after StartAsync returned</summary>
        public void ActivateLate() { IsActive = true; Activated?.Invoke(this); }
        public bool StopThrows { get; set; }
        public TimeSpan UpdateDuration { get; set; } = TimeSpan.Zero;
        public bool IsActive { get; set; }
        public int StopCount { get; private set; }
        public int DisposeCount { get; private set; }
        public List<byte[]> StartData { get; } = new();
        public List<byte[]> UpdateData { get; } = new();

        public int StartCount => StartData.Count;

        /// <summary>
        /// Holds the next start until the returned source is completed; <see cref="StartEntered"/> is completed
        /// when that start has begun. Makes interleavings deterministic without any delay.
        /// </summary>
        public TaskCompletionSource<bool> HoldNextStart()
        {
            StartEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _startGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            return _startGate;
        }

        public TaskCompletionSource StartEntered { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource<bool>? _startGate;

        public async Task<bool> StartAsync(AdvertisingInterval advertisingInterval, TxPowerLevel txPowerLevel, ushort manufacturerId, byte[] rawData)
        {
            lock (log) { log.Add($"start {name}"); }
            StartData.Add(rawData);

            TaskCompletionSource<bool>? gate = _startGate;
            _startGate = null;
            StartEntered.TrySetResult();
            if (gate != null)
            {
                await gate.Task;
            }

            IsActive = StartResult;
            return StartResult;
        }

        public async Task<bool> UpdateAsync(ushort manufacturerId, byte[] rawData)
        {
            lock (log) { log.Add($"update {name}"); }
            OnUpdate?.Invoke(UpdateData.Count);
            UpdateData.Add(rawData);
            await Task.Delay(UpdateDuration);
            return UpdateResults.Count > 0 ? UpdateResults.Dequeue() : UpdateResult;
        }

        public Task StopAsync()
        {
            lock (log) { log.Add($"stop {name}"); }
            StopCount++;
            IsActive = false;
            return StopThrows ? throw new InvalidOperationException("stop failed") : Task.CompletedTask;
        }

        public void Dispose() => DisposeCount++;
    }

    private readonly List<string> _log = new();

    /// <summary>creates fake slots and a group with stagger delay 0</summary>
    private (AdvertisingSetGroup Group, FakeSlot[] Slots) CreateGroup(int count)
    {
        var slots = Enumerable.Range(0, count).Select(i => new FakeSlot(_log, i.ToString())).ToArray();
        var group = new AdvertisingSetGroup(slots, TimeSpan.Zero, TimeSpan.FromMilliseconds(20), NullLogger.Instance);
        return (group, slots);
    }

    private static Task StartAsync(AdvertisingSetGroup group, byte value = 1)
        => group.StartAdvertiseAsync(AdvertisingInterval.Min, TxPowerLevel.Max, ManufacturerId, new[] { value });

    /// <summary>waits (polling) until the condition holds or the timeout expires</summary>
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(3);
        while (!condition() && DateTime.UtcNow < until)
        {
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task Start_StartsSetsInOrderAndReportsPacing()
    {
        var (group, slots) = CreateGroup(3);

        await StartAsync(group);
        await WaitUntilAsync(() => slots.All(s => s.IsActive));

        _log.Should().Equal("start 0", "start 1", "start 2");
        group.MinUpdateInterval.Should().Be(TimeSpan.FromMilliseconds(20));
    }

    [Fact]
    public async Task Start_FirstSetDoesNotWaitForExtraSets()
    {
        // a long stagger delay: the start of the first set must complete anyway
        var slots = new[] { new FakeSlot(_log, "0"), new FakeSlot(_log, "1") };
        var group = new AdvertisingSetGroup(slots, TimeSpan.FromSeconds(30), TimeSpan.Zero, NullLogger.Instance);

        var start = StartAsync(group);
        var finished = await Task.WhenAny(start, Task.Delay(2000, TestContext.Current.CancellationToken));

        finished.Should().BeSameAs(start);
        slots[0].IsActive.Should().BeTrue();
        slots[1].IsActive.Should().BeFalse();

        await group.StopAdvertiseAsync();
    }

    [Fact]
    public async Task Start_FirstSetFails_NoActiveSetAndUpdateRetriesIt()
    {
        var (group, slots) = CreateGroup(2);
        slots[0].StartResult = false;

        await StartAsync(group);
        await group.UpdateAdvertisedDataAsync(ManufacturerId, new byte[] { 2 });

        slots[0].IsActive.Should().BeFalse();
        // the first set is always handed the update, it restarts itself
        slots[0].UpdateData.Should().ContainSingle().Which.Should().Equal(2);
    }

    [Fact]
    public async Task Start_ExtraSetFails_KeepsWorkingSetsAndRampUpEnds()
    {
        var (group, slots) = CreateGroup(3);
        slots[1].StartResult = false;

        await StartAsync(group);
        await WaitUntilAsync(() => _log.Contains("start 1"));
        await group.UpdateAdvertisedDataAsync(ManufacturerId, new byte[] { 2 });

        _log.Should().NotContain("start 2");
        slots[0].UpdateData.Should().ContainSingle();
        slots[1].UpdateData.Should().BeEmpty();
        slots[2].UpdateData.Should().BeEmpty();
    }

    [Fact]
    public async Task Update_SendsNewestDataToAllActiveSets()
    {
        var (group, slots) = CreateGroup(2);
        await StartAsync(group);
        await WaitUntilAsync(() => slots[1].IsActive);

        await group.UpdateAdvertisedDataAsync(ManufacturerId, new byte[] { 7 });

        slots[0].UpdateData.Should().ContainSingle().Which.Should().Equal(7);
        slots[1].UpdateData.Should().ContainSingle().Which.Should().Equal(7);
    }

    [Fact]
    public async Task Update_OverlappingCalls_FinalDataOnAllSetsAndNoOverlappingRounds()
    {
        var (group, slots) = CreateGroup(2);
        foreach (var slot in slots)
        {
            slot.UpdateDuration = TimeSpan.FromMilliseconds(30);
        }

        await StartAsync(group);
        await WaitUntilAsync(() => slots[1].IsActive);

        var updates = Enumerable.Range(1, 10)
            .Select(i => group.UpdateAdvertisedDataAsync(ManufacturerId, new[] { (byte)(100 + i) }))
            .ToArray();
        await Task.WhenAll(updates);

        slots[0].UpdateData[^1].Should().Equal(110);
        slots[1].UpdateData[^1].Should().Equal(110);
        // updates that were overtaken by a newer one are coalesced
        slots[0].UpdateData.Count.Should().BeLessThan(10);
    }

    [Fact]
    public async Task Update_ExtraSetFails_IsDroppedOthersUnaffected()
    {
        var (group, slots) = CreateGroup(2);
        await StartAsync(group);
        await WaitUntilAsync(() => slots[1].IsActive);
        slots[1].UpdateResult = false;

        await group.UpdateAdvertisedDataAsync(ManufacturerId, new byte[] { 2 });
        await group.UpdateAdvertisedDataAsync(ManufacturerId, new byte[] { 3 });

        slots[0].UpdateData.Should().HaveCount(2);
        slots[1].UpdateData.Should().ContainSingle(); // not touched after its failure
    }

    [Fact]
    public async Task Update_ExtraSetFails_IsStoppedAndOthersAreUpdatedMeanwhile()
    {
        var (group, slots) = CreateGroup(3);
        await StartAsync(group);
        await WaitUntilAsync(() => slots.All(s => s.IsActive));
        slots[1].UpdateResult = false;

        await group.UpdateAdvertisedDataAsync(ManufacturerId, new byte[] { 2 });

        // the failed set must not keep the old telegram on air, the others got the new value
        slots[1].StopCount.Should().Be(1);
        slots[1].IsActive.Should().BeFalse();
        slots[0].StopCount.Should().Be(0);
        slots[2].StopCount.Should().Be(0);
        slots[0].UpdateData.Should().ContainSingle().Which.Should().Equal(2);
        slots[2].UpdateData.Should().ContainSingle().Which.Should().Equal(2);
    }

    [Fact]
    public async Task Update_ExtraSetUpdateThrows_IsStopped()
    {
        var (group, slots) = CreateGroup(2);
        await StartAsync(group);
        await WaitUntilAsync(() => slots[1].IsActive);
        slots[1].OnUpdate = _ => throw new InvalidOperationException("update failed");

        await group.UpdateAdvertisedDataAsync(ManufacturerId, new byte[] { 2 });

        slots[1].StopCount.Should().Be(1);
    }

    [Fact]
    public async Task Update_FirstSetFailsOnce_IsRetriedWithSameDataWithoutNewChange()
    {
        var (group, slots) = CreateGroup(1);
        await StartAsync(group);
        slots[0].UpdateResults.Enqueue(false);

        await group.UpdateAdvertisedDataAsync(ManufacturerId, new byte[] { 2 });

        slots[0].UpdateData.Select(d => d[0]).Should().Equal(2, 2);
        slots[0].StopCount.Should().Be(0);
    }

    [Fact]
    public async Task Update_FirstSetFailsAndNewerValueArrivesMeanwhile_RetryCarriesNewestData()
    {
        var (group, slots) = CreateGroup(1);
        await StartAsync(group);
        slots[0].UpdateResults.Enqueue(false);
        Task? newerUpdate = null;
        slots[0].OnUpdate = call =>
        {
            if (call == 0)
            {
                // a change arrives while the update is in flight (waits for the round, so it is not awaited here)
                newerUpdate = group.UpdateAdvertisedDataAsync(ManufacturerId, new byte[] { 3 });
            }
        };

        await group.UpdateAdvertisedDataAsync(ManufacturerId, new byte[] { 2 });
        await newerUpdate!;

        // the retry already carries 3 (the round of the change itself repeats it once, which is harmless)
        var sent = slots[0].UpdateData.Select(d => d[0]).ToArray();
        sent[0].Should().Be(2);
        sent[1].Should().Be(3);
        sent[^1].Should().Be(3);
    }

    [Fact]
    public async Task Update_FirstSetKeepsFailing_IsStoppedAndRestartedWithNewestDataByNextUpdate()
    {
        var (group, slots) = CreateGroup(1);
        await StartAsync(group);
        slots[0].UpdateResult = false;

        await group.UpdateAdvertisedDataAsync(ManufacturerId, new byte[] { 2 });

        // 1 attempt + 2 retries, then it is stopped instead of staying on air with old data
        slots[0].UpdateData.Should().HaveCount(3);
        slots[0].StopCount.Should().Be(1);
        slots[0].IsActive.Should().BeFalse();

        slots[0].UpdateResult = true;
        await group.UpdateAdvertisedDataAsync(ManufacturerId, new byte[] { 4 });

        slots[0].StartData.Should().HaveCount(2);
        slots[0].StartData[^1].Should().Equal(4);
        slots[0].IsActive.Should().BeTrue();
    }

    [Fact]
    public async Task LateStart_ExtraSetStartedAfterTimeoutWhileDataChanged_GetsNewestDataAtOnce()
    {
        var (group, slots) = CreateGroup(2);
        slots[1].StartResult = false; // the start callback does not arrive in time
        await StartAsync(group);
        await WaitUntilAsync(() => _log.Contains("start 1"));

        // the change is skipped for the set that is not active yet
        await group.UpdateAdvertisedDataAsync(ManufacturerId, new byte[] { 2 });
        slots[1].UpdateData.Should().BeEmpty();

        // the late callback: the set carries the data of the start call (1) and must be corrected without a new change
        slots[1].ActivateLate();
        await WaitUntilAsync(() => slots[1].UpdateData.Count > 0);

        slots[1].UpdateData.Should().ContainSingle().Which.Should().Equal(2);
    }

    [Fact]
    public async Task LateStart_ExtraSetWithCurrentData_IsNotUpdatedAgain()
    {
        var (group, slots) = CreateGroup(2);
        slots[1].StartResult = false;
        await StartAsync(group);
        await WaitUntilAsync(() => _log.Contains("start 1"));

        slots[1].ActivateLate();
        await Task.Delay(100, TestContext.Current.CancellationToken);

        slots[1].UpdateData.Should().BeEmpty();
    }

    [Fact]
    public async Task LateStart_ExtraSetFailsCatchUp_IsStopped()
    {
        var (group, slots) = CreateGroup(2);
        slots[1].StartResult = false;
        await StartAsync(group);
        await WaitUntilAsync(() => _log.Contains("start 1"));
        await group.UpdateAdvertisedDataAsync(ManufacturerId, new byte[] { 2 });
        slots[1].UpdateResult = false;

        slots[1].ActivateLate();
        await WaitUntilAsync(() => slots[1].StopCount > 0);

        slots[1].StopCount.Should().Be(1);
    }

    [Fact]
    public async Task LateStart_FirstSetStartedLate_GetsNewestData()
    {
        var (group, slots) = CreateGroup(1);
        slots[0].StartResult = false; // start callback not yet arrived
        await StartAsync(group);
        // the update is stored by the set while its start is in flight (the real set returns true then)
        await group.UpdateAdvertisedDataAsync(ManufacturerId, new byte[] { 2 });
        slots[0].UpdateData.Should().ContainSingle();

        // a restart of the set with older data, then a newer value: the late activation brings it up to date
        slots[0].UpdateData.Clear();
        await group.UpdateAdvertisedDataAsync(ManufacturerId, new byte[] { 5 });
        slots[0].ActivateLate();
        await Task.Delay(100, TestContext.Current.CancellationToken);

        // already handed 5 by the round: no second update is needed
        slots[0].UpdateData.Should().ContainSingle().Which.Should().Equal(5);
    }

    [Fact]
    public async Task Stop_StopsAllSetsEvenIfOneThrows()
    {
        var (group, slots) = CreateGroup(3);
        await StartAsync(group);
        await WaitUntilAsync(() => slots.All(s => s.IsActive));
        slots[0].StopThrows = true;

        await group.StopAdvertiseAsync();

        slots.Should().OnlyContain(s => s.StopCount == 1);
    }

    [Fact]
    public async Task Stop_DuringRampUp_PreventsLaterSetsFromStarting()
    {
        var slots = new[] { new FakeSlot(_log, "0"), new FakeSlot(_log, "1") };
        var group = new AdvertisingSetGroup(slots, TimeSpan.FromSeconds(30), TimeSpan.Zero, NullLogger.Instance);

        await StartAsync(group);
        await group.StopAdvertiseAsync();

        slots[1].StartData.Should().BeEmpty();
        slots[0].StopCount.Should().Be(1);
        slots[1].StopCount.Should().Be(1);
    }

    [Fact]
    public async Task Stop_Twice_IsHarmlessAndUpdateAfterStopDoesNothing()
    {
        var (group, slots) = CreateGroup(2);
        await StartAsync(group);
        await WaitUntilAsync(() => slots[1].IsActive);

        await group.StopAdvertiseAsync();
        await group.StopAdvertiseAsync();
        await group.UpdateAdvertisedDataAsync(ManufacturerId, new byte[] { 9 });

        slots.Should().OnlyContain(s => s.UpdateData.Count == 0);
    }

    [Fact]
    public async Task StartAfterStop_StartsAllSetsAgain()
    {
        var (group, slots) = CreateGroup(2);
        await StartAsync(group);
        await WaitUntilAsync(() => slots[1].IsActive);
        await group.StopAdvertiseAsync();

        await StartAsync(group, 5);
        await WaitUntilAsync(() => slots[1].IsActive);

        slots[0].StartData.Should().HaveCount(2);
        slots[1].StartData.Should().HaveCount(2);
        slots[1].StartData[^1].Should().Equal(5);
    }

    [Fact]
    public async Task Dispose_DisposesAllSets()
    {
        var (group, slots) = CreateGroup(2);
        await StartAsync(group);

        group.Dispose();

        slots.Should().OnlyContain(s => s.DisposeCount == 1);
    }

    [Fact]
    public async Task Stop_DuringFirstSetStart_StartsNoExtraSetAndStopsAll()
    {
        var (group, slots) = CreateGroup(3);
        var release = slots[0].HoldNextStart();

        var start = StartAsync(group);
        await slots[0].StartEntered.Task;
        var stop = group.StopAdvertiseAsync();
        release.SetResult(true);
        await Task.WhenAll(start, stop);

        slots[1].StartCount.Should().Be(0);
        slots[2].StartCount.Should().Be(0);
        slots.Should().OnlyContain(s => !s.IsActive);
        slots[0].StopCount.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task Dispose_DuringFirstSetStart_StartsNoExtraSet()
    {
        var (group, slots) = CreateGroup(3);
        var release = slots[0].HoldNextStart();

        var start = StartAsync(group);
        await slots[0].StartEntered.Task;
        group.Dispose();
        release.SetResult(true);
        await start;

        slots[1].StartCount.Should().Be(0);
        slots[2].StartCount.Should().Be(0);
        slots.Should().OnlyContain(s => s.DisposeCount == 1);
    }

    [Fact]
    public async Task StopAndNewStart_DuringFirstSetStart_RunsOnlyOneRampUp()
    {
        var (group, slots) = CreateGroup(3);
        var release = slots[0].HoldNextStart();

        var firstStart = StartAsync(group, 1);
        await slots[0].StartEntered.Task;
        var stop = group.StopAdvertiseAsync();
        var secondStart = StartAsync(group, 2);
        release.SetResult(true);
        await Task.WhenAll(firstStart, stop, secondStart);

        // the ramp-up of the second start is the only one
        await WaitUntilAsync(() => slots.All(s => s.IsActive));
        slots.Should().OnlyContain(s => s.IsActive);
        slots[1].StartCount.Should().Be(1);
        slots[2].StartCount.Should().Be(1);
        slots[1].StartData.Single().Should().Equal(2);

        await group.StopAdvertiseAsync();
        slots.Should().OnlyContain(s => !s.IsActive);
    }

    [Fact]
    public async Task Stop_DuringRestartOfFirstSet_LeavesNoSetRunning()
    {
        var (group, slots) = CreateGroup(1);
        await StartAsync(group);

        // three failed updates stop the first set, the next round restarts it
        slots[0].UpdateResult = false;
        await group.UpdateAdvertisedDataAsync(ManufacturerId, new byte[] { 2 });
        slots[0].IsActive.Should().BeFalse();
        slots[0].UpdateResult = true;

        var release = slots[0].HoldNextStart();
        var update = group.UpdateAdvertisedDataAsync(ManufacturerId, new byte[] { 3 });
        await slots[0].StartEntered.Task;
        var stop = group.StopAdvertiseAsync();
        release.SetResult(true);
        await Task.WhenAll(update, stop);

        slots[0].IsActive.Should().BeFalse();
        _log.Last().Should().Be("stop 0");
    }
}
