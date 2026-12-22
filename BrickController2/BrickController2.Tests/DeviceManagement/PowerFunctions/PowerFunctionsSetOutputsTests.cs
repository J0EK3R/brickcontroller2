using BrickController2.DeviceManagement;
using BrickController2.DeviceManagement.PowerFunctions;
using BrickController2.PlatformServices.Infrared;
using FluentAssertions;
using Moq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace BrickController2.Tests.DeviceManagement.PowerFunctions;

/// <summary>
/// Tests of Device.SetOutputs for Power Functions (IR): one IR packet carries both channels of a device,
/// so a batch must be applied together and read together.
/// </summary>
public sealed class PowerFunctionsSetOutputsTests
{
    /// <summary>
    /// Manager that records the batches it gets from the device.
    /// </summary>
    private sealed class RecordingManager : IPowerFunctionsManager
    {
        public List<(int Channel, int Value)[]> Batches { get; } = [];

        public Task<DeviceConnectionResult> ConnectDevice(PowerFunctionsDevice device) => Task.FromResult(DeviceConnectionResult.Ok);

        public Task DisconnectDevice(PowerFunctionsDevice device) => Task.CompletedTask;

        public void SetOutput(PowerFunctionsDevice device, int channel, int value) => throw new NotSupportedException();

        public void SetOutputs(PowerFunctionsDevice device, ReadOnlySpan<(int Channel, int Value)> outputs) => Batches.Add(outputs.ToArray());
    }

    /// <summary>
    /// Infrared service that records a copy of every packet (the manager reuses its buffer).
    /// </summary>
    private sealed class RecordingInfraredService : IInfraredService
    {
        private readonly List<int[]> _packets = [];

        public bool IsInfraredSupported => true;

        public bool IsCarrierFrequencySupported(int carrierFrequency) => true;

        public Task SendPacketAsync(int carrierFrequency, int[] packet)
        {
            lock (_packets)
            {
                _packets.Add((int[])packet.Clone());
            }
            return Task.CompletedTask;
        }

        public int Count
        {
            get { lock (_packets) { return _packets.Count; } }
        }

        public int[][] PacketsFrom(int index)
        {
            lock (_packets) { return _packets.Skip(index).ToArray(); }
        }
    }

    [Fact]
    public void Device_SetOutputs_ForwardsScaledBatchToManagerInOneCall()
    {
        var manager = new RecordingManager();
        var device = new PowerFunctionsDevice("PF", "0", [], manager, Mock.Of<IDeviceRepository>());

        device.SetOutputs([new(0, 1f), new(1, -0.5f), new(0, 2f)]);

        // 7 steps per direction, values are cut to -1..1 first
        manager.Batches.Should().ContainSingle().Which.Should().Equal((0, 7), (1, -3), (0, 7));
    }

    [Fact]
    public void Device_SetOutputs_IllegalChannel_ThrowsAndForwardsNothing()
    {
        var manager = new RecordingManager();
        var device = new PowerFunctionsDevice("PF", "0", [], manager, Mock.Of<IDeviceRepository>());

        Action action = () => device.SetOutputs([new(0, 1f), new(device.NumberOfChannels, 1f)]);

        action.Should().Throw<ArgumentOutOfRangeException>();
        manager.Batches.Should().BeEmpty();
    }

    [Fact]
    public async Task Manager_SetOutputs_SendsBothChannelsInOnePacket()
    {
        var infrared = new RecordingInfraredService();
        var manager = new PowerFunctionsManager(infrared);
        var device = new PowerFunctionsDevice("PF", "0", [], manager, Mock.Of<IDeviceRepository>());
        await manager.ConnectDevice(device);
        try
        {
            await WaitUntilIdle(infrared);
            var before = infrared.Count;

            manager.SetOutputs(device, [(0, 3), (1, -2)]);

            // wait for the packet carrying the batch, none of the packets since the batch may carry only a part of it
            await WaitUntil(() => infrared.PacketsFrom(before).Any(p => Decode(p).Equals((3, 14))));
            infrared.PacketsFrom(before).Select(Decode).Distinct().Should().Equal((3, 14));
        }
        finally
        {
            await manager.DisconnectDevice(device);
        }
    }

    [Fact]
    public void Manager_SetOutputs_AppliesBatchWhileHoldingOutputLock()
    {
        var manager = new PowerFunctionsManager(new RecordingInfraredService());
        var device = new PowerFunctionsDevice("PF", "0", [], manager, Mock.Of<IDeviceRepository>());
        var outputLock = typeof(PowerFunctionsManager).GetField("_outputLock", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;
        Task writer;

        lock (outputLock)
        {
            writer = Task.Run(() => manager.SetOutputs(device, [(0, 3), (1, -2)]));

            writer.Wait(TimeSpan.FromMilliseconds(300)).Should().BeFalse("a batch must wait for the lock of the IR thread");
        }

        writer.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
    }

    [Fact]
    public async Task Manager_IrThread_WaitsForOutputLockBeforeReadingValues()
    {
        var infrared = new RecordingInfraredService();
        var manager = new PowerFunctionsManager(infrared);
        var device = new PowerFunctionsDevice("PF", "0", [], manager, Mock.Of<IDeviceRepository>());
        await manager.ConnectDevice(device);
        try
        {
            await WaitUntilIdle(infrared);
            var outputLock = typeof(PowerFunctionsManager).GetField("_outputLock", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;

            int countWhileLocked;
            lock (outputLock)
            {
                // the new value makes the IR thread read the values, which must wait for the lock held by the writer
                manager.SetOutput(device, 0, 3);
                Thread.Sleep(300);
                countWhileLocked = infrared.Count;
                Thread.Sleep(300);
                infrared.Count.Should().Be(countWhileLocked, "the IR thread must not read the values while a batch is applied");
            }

            await WaitUntil(() => infrared.Count > countWhileLocked);
        }
        finally
        {
            await manager.DisconnectDevice(device);
        }
    }

    /// <summary>
    /// Decodes the two output nibbles of a packet of the manager (start pair, 4 nibbles of 4 bit pairs, stop pair).
    /// The first nibble (address) is skipped. A bit is one if its gap is the long one.
    /// </summary>
    private static (int Channel0, int Channel1) Decode(int[] packet)
    {
        int Nibble(int index) => Enumerable.Range(0, 4).Aggregate(0, (n, bit) => (n << 1) | (packet[2 + (index * 4 + bit) * 2 + 1] > 400 ? 1 : 0));
        return (Nibble(1), Nibble(2));
    }

    /// <summary>
    /// Waits until the IR thread stopped sending (all send attempts of the initial zero packets are used up).
    /// </summary>
    private static async Task WaitUntilIdle(RecordingInfraredService infrared)
    {
        var last = -1;
        for (int i = 0; i < 100 && infrared.Count != last; i++)
        {
            last = infrared.Count;
            await Task.Delay(200);
        }
        infrared.Count.Should().Be(last, "the IR thread has to become idle");
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (int i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(50);
        }
        condition().Should().BeTrue();
    }
}
