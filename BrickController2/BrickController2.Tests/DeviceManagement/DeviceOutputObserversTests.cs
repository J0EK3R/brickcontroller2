// Tests of the output observer registry (DeviceOutputObservers) and of Device.ApplyOutput.
// The registry is static and xunit runs test classes in parallel: every test uses its own device
// and a recording observer that ignores all other devices; every test disposes its registration.
using BrickController2.DeviceManagement;
using FluentAssertions;
using Moq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace BrickController2.Tests.DeviceManagement;

// the observer registry is static: classes that use it run one after the other
[Collection("DeviceOutputObservers")]
public class DeviceOutputObserversTests
{
    /// <summary>
    /// Observer that records the calls for one device only.
    /// </summary>
    private sealed class Recorder(Device device, Action<int, float>? onChanged = null) : IDeviceOutputObserver
    {
        private readonly object _lock = new();
        private readonly List<(int Channel, float Value)> _calls = [];

        public List<(int Channel, float Value)> Calls
        {
            get { lock (_lock) { return [.. _calls]; } }
        }

        public void OnOutputChanged(Device source, int channel, float value)
        {
            if (!ReferenceEquals(source, device))
            {
                return;
            }
            lock (_lock) { _calls.Add((channel, value)); }
            onChanged?.Invoke(channel, value);
        }
    }

    /// <summary>
    /// Observer that always throws.
    /// </summary>
    private sealed class ThrowingObserver : IDeviceOutputObserver
    {
        public void OnOutputChanged(Device device, int channel, float value) => throw new InvalidOperationException("boom");
    }

    private static Mock<Device> CreateDevice()
        => new("FakeDevice", "00:00:00:00:00:00", Mock.Of<IDeviceRepository>());

    [Fact]
    public void WithoutObservers_PublishDoesNothing()
    {
        var device = CreateDevice().Object;

        DeviceOutputObservers.Publish(device, 0, 0.5f);

        DeviceOutputObservers.TryGetLastValue(device, 0, out _).Should().BeFalse();
        DeviceOutputObservers.GetLastValues(device).Should().BeEmpty();
    }

    [Fact]
    public void HasObservers_IsTrueWhileRegistered()
    {
        var device = CreateDevice().Object;

        var registration = DeviceOutputObservers.Add(new Recorder(device));
        DeviceOutputObservers.HasObservers.Should().BeTrue();
        registration.Dispose();
        registration.Dispose(); // idempotent
    }

    [Fact]
    public void FirstValue_IsReported_EvenWhenZero()
    {
        var device = CreateDevice().Object;
        var recorder = new Recorder(device);
        using var reg = DeviceOutputObservers.Add(recorder);

        DeviceOutputObservers.Publish(device, 1, 0f);

        recorder.Calls.Should().Equal((1, 0f));
    }

    [Fact]
    public void SameValue_IsNotReportedAgain_ChangedValueIs()
    {
        var device = CreateDevice().Object;
        var recorder = new Recorder(device);
        using var reg = DeviceOutputObservers.Add(recorder);

        DeviceOutputObservers.Publish(device, 0, 0.5f);
        DeviceOutputObservers.Publish(device, 0, 0.5f);
        DeviceOutputObservers.Publish(device, 0, 0.25f);

        recorder.Calls.Should().Equal((0, 0.5f), (0, 0.25f));
    }

    [Fact]
    public void Values_AreClamped_AndNanBecomesZero()
    {
        var device = CreateDevice().Object;
        var recorder = new Recorder(device);
        using var reg = DeviceOutputObservers.Add(recorder);

        DeviceOutputObservers.Publish(device, 0, 2f);
        DeviceOutputObservers.Publish(device, 0, -3f);
        DeviceOutputObservers.Publish(device, 0, float.NaN);

        recorder.Calls.Select(c => c.Value).Should().Equal(1f, -1f, 0f);
    }

    [Fact]
    public void Channels_AreTrackedIndependently()
    {
        var device = CreateDevice().Object;
        var recorder = new Recorder(device);
        using var reg = DeviceOutputObservers.Add(recorder);

        DeviceOutputObservers.Publish(device, 0, 1f);
        DeviceOutputObservers.Publish(device, 1, 1f);

        recorder.Calls.Should().Equal((0, 1f), (1, 1f));
    }

    [Fact]
    public void TwoObservers_AreBothCalled_InRegistrationOrder()
    {
        var device = CreateDevice().Object;
        var order = new List<string>();
        var first = new Recorder(device, (_, _) => { lock (order) { order.Add("first"); } });
        var second = new Recorder(device, (_, _) => { lock (order) { order.Add("second"); } });
        using var r1 = DeviceOutputObservers.Add(first);
        using var r2 = DeviceOutputObservers.Add(second);

        DeviceOutputObservers.Publish(device, 0, 1f);

        order.Should().Equal("first", "second");
    }

    [Fact]
    public void Dispose_RemovesTheObserver()
    {
        var device = CreateDevice().Object;
        var kept = new Recorder(device);
        var removed = new Recorder(device);
        using var r1 = DeviceOutputObservers.Add(kept);
        var r2 = DeviceOutputObservers.Add(removed);

        r2.Dispose();
        DeviceOutputObservers.Publish(device, 0, 1f);

        kept.Calls.Should().HaveCount(1);
        removed.Calls.Should().BeEmpty();
    }

    [Fact]
    public void RemovingTheLastObserver_ClearsTheStoredValues()
    {
        var device = CreateDevice().Object;
        var registration = DeviceOutputObservers.Add(new Recorder(device));
        DeviceOutputObservers.Publish(device, 0, 1f);

        registration.Dispose();
        // another test may hold an observer at the moment: only meaningful for the own observer, so register anew
        var recorder = new Recorder(device);
        using var reg = DeviceOutputObservers.Add(recorder);
        DeviceOutputObservers.Publish(device, 0, 1f);

        recorder.Calls.Should().Equal((0, 1f));
    }

    [Fact]
    public void FailingObserver_DoesNotStopOthers_AndDoesNotThrow()
    {
        var mock = CreateDevice();
        var recorder = new Recorder(mock.Object);
        using var r1 = DeviceOutputObservers.Add(new ThrowingObserver());
        using var r2 = DeviceOutputObservers.Add(recorder);

        var act = () => mock.Object.ApplyOutput(0, 0.5f);

        act.Should().NotThrow();
        recorder.Calls.Should().Equal((0, 0.5f));
    }

    [Fact]
    public void ApplyOutput_CallsSetOutputOnce_ThenNotifies()
    {
        var mock = CreateDevice();
        var notifiedAfterSet = false;
        var setCalls = 0;
        mock.Setup(d => d.SetOutput(2, 0.75f)).Callback(() => setCalls++);
        var recorder = new Recorder(mock.Object, (_, _) => notifiedAfterSet = setCalls == 1);
        using var reg = DeviceOutputObservers.Add(recorder);

        mock.Object.ApplyOutput(2, 0.75f);

        mock.Verify(d => d.SetOutput(2, 0.75f), Times.Once);
        notifiedAfterSet.Should().BeTrue();
        recorder.Calls.Should().Equal((2, 0.75f));
    }

    [Fact]
    public void ApplyOutput_PublishesNothing_WhenSetOutputThrows()
    {
        var mock = CreateDevice();
        mock.Setup(d => d.SetOutput(It.IsAny<int>(), It.IsAny<float>())).Throws<InvalidOperationException>();
        var recorder = new Recorder(mock.Object);
        using var reg = DeviceOutputObservers.Add(recorder);

        var act = () => mock.Object.ApplyOutput(0, 1f);

        act.Should().Throw<InvalidOperationException>();
        recorder.Calls.Should().BeEmpty();
    }

    [Fact]
    public void Forget_MakesTheSameValueReportedAgain()
    {
        var device = CreateDevice().Object;
        var recorder = new Recorder(device);
        using var reg = DeviceOutputObservers.Add(recorder);
        DeviceOutputObservers.Publish(device, 0, 1f);

        DeviceOutputObservers.Forget(device);
        DeviceOutputObservers.Publish(device, 0, 1f);

        recorder.Calls.Should().Equal((0, 1f), (0, 1f));
    }

    [Fact]
    public void LastValues_AreAvailable_AndTheSnapshotIsACopy()
    {
        var device = CreateDevice().Object;
        using var reg = DeviceOutputObservers.Add(new Recorder(device));
        DeviceOutputObservers.Publish(device, 0, 0.5f);
        DeviceOutputObservers.Publish(device, 3, -1f);

        DeviceOutputObservers.TryGetLastValue(device, 3, out var value).Should().BeTrue();
        value.Should().Be(-1f);
        DeviceOutputObservers.TryGetLastValue(device, 1, out _).Should().BeFalse();

        var snapshot = DeviceOutputObservers.GetLastValues(device);
        snapshot.Should().BeEquivalentTo(new Dictionary<int, float> { [0] = 0.5f, [3] = -1f });
        DeviceOutputObservers.Publish(device, 0, 0.1f);
        snapshot[0].Should().Be(0.5f);
    }

    [Fact]
    public void WithoutObservers_PublishDoesNotAllocate()
    {
        var device = CreateDevice().Object;
        DeviceOutputObservers.HasObservers.Should().BeFalse("this test needs an empty registry; static state is shared");
        DeviceOutputObservers.Publish(device, 0, 1f); // warm-up

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            DeviceOutputObservers.Publish(device, i % 4, 0.5f);
        }
        var after = GC.GetAllocatedBytesForCurrentThread();

        (after - before).Should().Be(0);
    }

    [Fact]
    public async Task ConcurrentPublish_NeverReportsTheSameValueTwiceInARow()
    {
        var device = CreateDevice().Object;
        var recorder = new Recorder(device);
        using var reg = DeviceOutputObservers.Add(recorder);
        var stop = false;

        // another thread keeps adding and removing an observer for a different device
        var other = CreateDevice().Object;
        var churn = Task.Run(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                DeviceOutputObservers.Add(new Recorder(other)).Dispose();
            }
        });

        var workers = Enumerable.Range(0, 8).Select(w => Task.Run(() =>
        {
            for (var i = 0; i < 5000; i++)
            {
                DeviceOutputObservers.Publish(device, i % 4, ((i + w) % 3) / 2f);
            }
        })).ToArray();

        await Task.WhenAll(workers);
        Volatile.Write(ref stop, true);
        await churn;

        foreach (var group in recorder.Calls.GroupBy(c => c.Channel))
        {
            var values = group.Select(c => c.Value).ToList();
            for (var i = 1; i < values.Count; i++)
            {
                values[i].Should().NotBe(values[i - 1]);
            }
        }
    }
}
