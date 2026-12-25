using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Ble;
using BrickController2.McpServer.Control.Raw;
using BrickController2.PlatformServices.BluetoothLE;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.Mcp;

/// <summary>
/// The BLE decorator: pass-through, write gate, framing, owner detection and the raw write path.
/// </summary>
public class ControlGateTests
{
    private const string Drive = "T14407FFF000000000000000W";
    private readonly ControlClock _clock = new();
    private readonly FakeBleService _inner = new();
    private readonly ConnectionRegistry _registry = new();
    private readonly GatedBluetoothLEService _service;
    private readonly TwProfile _profile = new();

    public ControlGateTests()
    {
        _service = new GatedBluetoothLEService(_inner, _registry, new FixedProfileLookup(_profile), _clock);
    }

    private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);

    private async Task<(GatedBluetoothLEDevice Device, FakeBleDevice Fake)> ConnectedAsync(string address = "AA")
    {
        // The connect is started by MCP: only those connections are gated and raw-capable.
        GatedBluetoothLEDevice device;
        using (ConnectionOrigin.BeginMcp(TestIds.Of(address), address))
        {
            device = (GatedBluetoothLEDevice)(await _service.GetKnownDeviceAsync(address))!;
        }

        await device.ConnectAndDiscoverServicesAsync(false, (_, _) => { }, _ => { }, CancellationToken.None);
        return (device, _inner.For(address));
    }

    private async Task Pump(Task task)
    {
        // Ends by completion or after 10 s of real time (see ControlHarness.Pump).
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!task.IsCompleted && watch.Elapsed < TimeSpan.FromSeconds(10))
        {
            _clock.Advance(TimeSpan.FromMilliseconds(5));
            await Task.Yield();
        }

        await task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static IEnumerable<byte[]> Chunks(string message) => message.Chunk(20).Select(c => Ascii(new string(c)));

    [Fact]
    public async Task Wrapper_ForwardsResultsAndKeepsTheServicesEnumerableUsable()
    {
        var (device, fake) = await ConnectedAsync();

        var services = await device.ConnectAndDiscoverServicesAsync(false, (_, _) => { }, _ => { }, CancellationToken.None);

        services!.Should().BeOfType<List<IGattService>>();
        device.CanWriteRaw.Should().BeTrue();
        (await device.ReadAsync(fake.WriteCharacteristic, CancellationToken.None))!.Should().Equal([1]);
        (await device.EnableNotificationAsync(fake.WriteCharacteristic, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task Wrapper_SinglePassServicesAreMaterialisedSoTheDeviceStillSeesThem()
    {
        _inner.For("SP").SinglePassServices = true;
        GatedBluetoothLEDevice device;
        using (ConnectionOrigin.BeginMcp(TestIds.Of("SP"), "SP"))
        {
            device = (GatedBluetoothLEDevice)(await _service.GetKnownDeviceAsync("SP"))!;
        }

        var services = await device.ConnectAndDiscoverServicesAsync(false, (_, _) => { }, _ => { }, CancellationToken.None);

        services!.Count().Should().Be(1);
        services!.Count().Should().Be(1, "a second enumeration by the device must work");
        device.CanWriteRaw.Should().BeTrue();
    }

    [Fact]
    public async Task AppOwnedConnection_IsAPurePassThroughWithoutGateOrRawPath_ButTheFramerStillSeesTheWrites()
    {
        var device = (GatedBluetoothLEDevice)(await _service.GetKnownDeviceAsync("AP"))!;
        var fake = _inner.For("AP");
        var services = await device.ConnectAndDiscoverServicesAsync(false, (_, _) => { }, _ => { }, CancellationToken.None);
        var hang = new TaskCompletionSource<bool>();
        var inFlight = 0;
        fake.OnWrite = (_, _) =>
        {
            Interlocked.Increment(ref inFlight);
            return hang.Task;
        };

        var first = device.WriteNoResponseAsync(fake.WriteCharacteristic, Ascii("T00EW"), CancellationToken.None);
        var second = device.WriteNoResponseAsync(fake.WriteCharacteristic, Ascii("T00CW"), CancellationToken.None);
        inFlight.Should().Be(2, "no gate: both writes reach the inner device at once, exactly as without the decorator");
        hang.SetResult(true);
        await Task.WhenAll(first, second);

        services!.Should().NotBeOfType<List<IGattService>>("services are handed over untouched");
        device.CanWriteRaw.Should().BeFalse();
        (await device.WriteRawAsync([Ascii("T00EW")], TimeSpan.FromSeconds(1), CancellationToken.None)).Status.Should().Be(RawWriteStatus.NoChannel);
        device.Framer!.LastMessage!.Ascii.Should().BeOneOf("T00EW", "T00CW");
    }

    [Fact]
    public async Task Wrapper_FramerSeesTheBytesThatWereSent_EvenWhenTheCallerReusesItsBufferDuringTheWrite()
    {
        var (device, fake) = await ConnectedAsync();
        var buffer = Ascii("T00EW");
        var release = new TaskCompletionSource<bool>();
        fake.OnWrite = (_, _) => release.Task;

        var write = device.WriteNoResponseAsync(fake.WriteCharacteristic, buffer, CancellationToken.None);
        Array.Fill(buffer, (byte)'x'); // the caller reuses its buffer while the write is in flight
        release.SetResult(true);
        await write;

        device.Framer!.LastMessage!.Ascii.Should().Be("T00EW");
    }

    [Fact]
    public async Task Wrapper_FailedAndThrowingWritesAreForwardedUnchangedAndReleaseTheGate()
    {
        var (device, fake) = await ConnectedAsync();
        var failure = new InvalidOperationException("boom");
        fake.OnWrite = (data, _) => data.Length == 1 ? throw failure : Task.FromResult(false);

        (await device.WriteNoResponseAsync(fake.WriteCharacteristic, Ascii("T00EW"), CancellationToken.None)).Should().BeFalse();
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => device.WriteNoResponseAsync(fake.WriteCharacteristic, [1], CancellationToken.None));
        thrown.Should().BeSameAs(failure);

        fake.OnWrite = null;
        (await device.WriteNoResponseAsync(fake.WriteCharacteristic, Ascii("T00EW"), CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task Wrapper_CancelledTokenStillReachesTheInnerWrite()
    {
        var (device, fake) = await ConnectedAsync();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await device.WriteNoResponseAsync(fake.WriteCharacteristic, Ascii("T00EW"), cts.Token);

        fake.Snapshot().Should().Equal("T00EW");
    }

    [Fact]
    public async Task Wrapper_DeviceWritesFeedTheFramerAcrossChunks()
    {
        var (device, fake) = await ConnectedAsync();

        foreach (var chunk in Chunks(Drive))
        {
            await device.WriteNoResponseAsync(fake.WriteCharacteristic, chunk, CancellationToken.None);
        }

        await device.WriteNoResponseAsync(fake.WriteCharacteristic, [1], CancellationToken.None);
        await device.WriteNoResponseAsync(fake.WriteCharacteristic, Ascii("T00CW"), CancellationToken.None);

        device.Framer!.LastDrive!.Ascii.Should().Be(Drive);
    }

    [Fact]
    public async Task Wrapper_AcknowledgeIsNeverTheLastDriveTelegram()
    {
        var (device, fake) = await ConnectedAsync();
        await device.WriteNoResponseAsync(fake.WriteCharacteristic, [1], CancellationToken.None);

        device.Framer!.LastDrive.Should().BeNull();
    }

    [Fact]
    public async Task RawWrite_WritesChunksOfAtMostTwentyBytesContiguously()
    {
        var (device, fake) = await ConnectedAsync();

        var outcome = await device.WriteRawAsync([Ascii(Drive), Ascii("T00EW")], TimeSpan.FromSeconds(1), CancellationToken.None);

        outcome.Status.Should().Be(RawWriteStatus.Ok);
        outcome.Chunks.Should().Be(3);
        outcome.Bytes.Should().Be(30);
        fake.Snapshot().Should().Equal(Drive[..20], Drive[20..], "T00EW");
    }

    [Fact]
    public async Task RawWrite_WaitsWhileTheDeviceIsInTheMiddleOfItsMessage_ThenNeverLandsBetweenItsChunks()
    {
        var (device, fake) = await ConnectedAsync();
        var chunks = Chunks(Drive).ToArray();
        await device.WriteNoResponseAsync(fake.WriteCharacteristic, chunks[0], CancellationToken.None);

        var raw = device.WriteRawAsync([Ascii("T00CW")], TimeSpan.FromSeconds(1), CancellationToken.None);
        for (var i = 0; i < 20; i++)
        {
            _clock.Advance(TimeSpan.FromMilliseconds(10));
            await Task.Yield();
        }

        raw.IsCompleted.Should().BeFalse("the device has not finished its message yet");
        await device.WriteNoResponseAsync(fake.WriteCharacteristic, chunks[1], CancellationToken.None);
        await Pump(raw);

        (await raw).Status.Should().Be(RawWriteStatus.Ok);
        fake.Snapshot().Should().Equal(Drive[..20], Drive[20..], "T00CW");
    }

    [Fact]
    public async Task RawWrite_AHubThatStaysHalfWrittenDoesNotBlockTheGateForever()
    {
        var (device, fake) = await ConnectedAsync();
        await device.WriteNoResponseAsync(fake.WriteCharacteristic, Chunks(Drive).First(), CancellationToken.None);

        var raw = device.WriteRawAsync([Ascii("T00CW")], TimeSpan.FromSeconds(1), CancellationToken.None);
        await Pump(raw);

        (await raw).Status.Should().Be(RawWriteStatus.Ok);
        fake.Snapshot().Last().Should().Be("T00CW");
    }

    [Fact]
    public async Task RawWrite_BusyWhenAnInnerWriteHangs_AndTheDevicesOwnNextWriteFailsOpenAfterThreeSeconds()
    {
        var (device, fake) = await ConnectedAsync();
        var hang = new TaskCompletionSource<bool>();
        var first = true;
        fake.OnWrite = (_, _) =>
        {
            if (first)
            {
                first = false;
                return hang.Task;
            }

            return Task.FromResult(true);
        };
        var stuck = device.WriteNoResponseAsync(fake.WriteCharacteristic, Ascii("T00EW"), CancellationToken.None);

        var raw = device.WriteRawAsync([Ascii("T00CW")], TimeSpan.FromSeconds(1), CancellationToken.None);
        await Pump(raw);
        (await raw).Status.Should().Be(RawWriteStatus.Busy);

        // The device's own next write waits at most 3 s and then writes without the gate (never blocked forever).
        var second = device.WriteNoResponseAsync(fake.WriteCharacteristic, Ascii("T00EW"), CancellationToken.None);
        await Pump(second);
        (await second).Should().BeTrue();

        hang.SetResult(true);
        (await stuck).Should().BeTrue();
    }

    [Fact]
    public async Task RawWrite_RetriesAChunkOnceAndReportsAPartialMessageWithoutRecoveryBytes()
    {
        var (device, fake) = await ConnectedAsync();
        var calls = 0;
        fake.OnWrite = (_, _) => Task.FromResult(++calls == 1); // first chunk ok, second chunk fails twice

        var outcome = await device.WriteRawAsync([Ascii(Drive)], TimeSpan.FromSeconds(1), CancellationToken.None);

        outcome.Status.Should().Be(RawWriteStatus.WriteFailed);
        outcome.Partial.Should().BeTrue();
        outcome.Chunks.Should().Be(1);
        calls.Should().Be(3);
        fake.Snapshot().Should().HaveCount(1);

        // The gate is free again: the device's own write goes through immediately.
        fake.OnWrite = null;
        (await device.WriteNoResponseAsync(fake.WriteCharacteristic, Ascii("T00EW"), CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task RawWrite_ConcurrentWithTheDevicesOwnMessages_NeverInterleaves()
    {
        // Stress test of the gate on the system clock: a pumped fake clock can run ahead of the competing threads and would
        // make the gate wait time out (fail open) or a half written message stale, which is not what is tested here.
        var service = new GatedBluetoothLEService(_inner, _registry, new FixedProfileLookup(new TwProfile(TimeSpan.FromHours(1))), TimeProvider.System);
        GatedBluetoothLEDevice device;
        using (ConnectionOrigin.BeginMcp(TestIds.Of("IL"), "IL"))
        {
            device = (GatedBluetoothLEDevice)(await service.GetKnownDeviceAsync("IL"))!;
        }

        await device.ConnectAndDiscoverServicesAsync(false, (_, _) => { }, _ => { }, CancellationToken.None);
        var fake = _inner.For("IL");
        var messages = Enumerable.Range(0, 30).Select(_ => Drive).ToArray();
        var deviceWriter = Task.Run(async () =>
        {
            foreach (var message in messages)
            {
                foreach (var chunk in Chunks(message))
                {
                    await device.WriteNoResponseAsync(fake.WriteCharacteristic, chunk, CancellationToken.None);
                    await Task.Yield();
                }
            }
        });
        var rawWriter = Task.Run(async () =>
        {
            for (var i = 0; i < 30; i++)
            {
                var send = await device.WriteRawAsync([Ascii("T00CW"), Ascii("T00EW")], TimeSpan.FromSeconds(10), CancellationToken.None);
                send.Status.Should().Be(RawWriteStatus.Ok);
            }
        });

        await Task.WhenAll(deviceWriter, rawWriter).WaitAsync(TimeSpan.FromSeconds(30));

        // Every device message must be 20 + 5 contiguous, raw messages whole.
        var log = fake.Snapshot();
        log.Count(l => l == "T00CW").Should().Be(30);
        for (var i = 0; i < log.Length; i++)
        {
            if (log[i] == Drive[..20])
            {
                log[i + 1].Should().Be(Drive[20..], "a raw chunk must never land between two chunks of a device message");
            }
        }
    }

    [Fact]
    public async Task RawWrite_WithoutProfileOrCharacteristic_IsNoChannel()
    {
        var service = new GatedBluetoothLEService(_inner, _registry, new FixedProfileLookup(null), _clock);
        GatedBluetoothLEDevice device;
        using (ConnectionOrigin.BeginMcp(TestIds.Of("CC"), "CC"))
        {
            device = (GatedBluetoothLEDevice)(await service.GetKnownDeviceAsync("CC"))!;
        }

        await device.ConnectAndDiscoverServicesAsync(false, (_, _) => { }, _ => { }, CancellationToken.None);

        (await device.WriteRawAsync([Ascii("T00EW")], TimeSpan.FromSeconds(1), CancellationToken.None)).Status.Should().Be(RawWriteStatus.NoChannel);
        device.Framer.Should().BeNull();
    }

    [Fact]
    public async Task Service_OwnerIsMcpInsideTheScopeAndAppOtherwise()
    {
        using (ConnectionOrigin.BeginMcp(TestIds.Of("AA"), "AA"))
        {
            await _service.GetKnownDeviceAsync("AA");
        }

        await _service.GetKnownDeviceAsync("BB");

        _registry.Get(TestIds.Of("AA"))!.Owner.Should().Be(ConnectionOwner.Mcp);
        _registry.Get(TestIds.Of("BB"))!.Owner.Should().Be(ConnectionOwner.App);
    }

    [Fact]
    public async Task Service_OriginMarkerFlowsThroughAwaitsButNotIntoConcurrentConnects()
    {
        var release = new TaskCompletionSource();
        var mcp = Task.Run(async () =>
        {
            using var scope = ConnectionOrigin.BeginMcp(TestIds.Of("AA"), "AA");
            await release.Task;
            await Task.Yield();
            await _service.GetKnownDeviceAsync("AA");
        });
        var app = Task.Run(async () =>
        {
            await release.Task;
            await _service.GetKnownDeviceAsync("AA2");
        });

        release.SetResult();
        await Task.WhenAll(mcp, app);

        _registry.Get(TestIds.Of("AA"))!.Owner.Should().Be(ConnectionOwner.Mcp);
        _registry.Get(TestIds.Of("AA2"))!.Owner.Should().Be(ConnectionOwner.App);
        ConnectionOrigin.McpDeviceId("AA").Should().BeNull("the scope ended with the flow");
    }

    [Fact]
    public void Origin_MarkerCarriesTheDeviceIdAndEndsWithTheScope()
    {
        using (ConnectionOrigin.BeginMcp("MK6#X", "X"))
        {
            ConnectionOrigin.McpDeviceId("X").Should().Be("MK6#X");
            ConnectionOrigin.McpDeviceId("x").Should().Be("MK6#X", "addresses compare case-insensitively");
            ConnectionOrigin.McpDeviceId("Y").Should().BeNull("another address is not part of this connect");
        }

        ConnectionOrigin.McpDeviceId("X").Should().BeNull();
    }

    [Fact]
    public async Task Service_TwoDevicesOfOneAddressGetOwnEntriesWhenMcpConnectsThem()
    {
        var lookup = new DeviceListLookup([new ControlTestDevice("SH", _inner, deviceType: DeviceType.MK6, usesBle: false), new ControlTestDevice("SH", _inner, deviceType: DeviceType.MK4, usesBle: false)], _profile);
        var service = new GatedBluetoothLEService(_inner, _registry, lookup, _clock);

        using (ConnectionOrigin.BeginMcp("MK6#SH", "SH"))
        {
            await service.GetKnownDeviceAsync("SH");
        }

        using (ConnectionOrigin.BeginMcp("MK4#SH", "SH"))
        {
            await service.GetKnownDeviceAsync("SH");
        }

        _registry.Get("MK6#SH")!.Owner.Should().Be(ConnectionOwner.Mcp);
        _registry.Get("MK4#SH")!.Owner.Should().Be(ConnectionOwner.Mcp);
    }

    [Fact]
    public async Task Service_AppConnectOfAnAmbiguousAddressIsNotRegisteredButStillWrapped()
    {
        var lookup = new DeviceListLookup([new ControlTestDevice("SH", _inner, deviceType: DeviceType.MK6), new ControlTestDevice("SH", _inner, deviceType: DeviceType.MK4)], _profile);
        var service = new GatedBluetoothLEService(_inner, _registry, lookup, _clock);

        var device = await service.GetKnownDeviceAsync("SH");

        device.Should().BeOfType<GatedBluetoothLEDevice>();
        _registry.Get("MK6#SH").Should().BeNull();
        _registry.Get("MK4#SH").Should().BeNull();
    }

    [Fact]
    public async Task Service_EntryIsRemovedOnDisconnectAndOnRemoteLoss()
    {
        var (device, fake) = await ConnectedAsync("AA");
        await device.DisconnectAsync();
        _registry.Get(TestIds.Of("AA")).Should().BeNull();

        var lost = 0;
        var second = (GatedBluetoothLEDevice)(await _service.GetKnownDeviceAsync("BB"))!;
        await second.ConnectAndDiscoverServicesAsync(false, (_, _) => { }, _ => lost++, CancellationToken.None);
        _registry.Get(TestIds.Of("BB")).Should().NotBeNull();
        _inner.For("BB").DisconnectCallback!(_inner.For("BB"));

        _registry.Get(TestIds.Of("BB")).Should().BeNull();
        lost.Should().Be(1, "the app's own callback must still run");
        fake.Connected.Should().BeFalse();
    }

    [Fact]
    public async Task Service_DoesNotRemoveAnAdoptedMcpEntryAndNeverBreaksTheConnect()
    {
        var device = new ControlTestDevice("AA", _service);
        using (ConnectionOrigin.BeginMcp(TestIds.Of("AA"), "AA"))
        {
            await device.ConnectAsync(false, _ => { }, [], true, true, CancellationToken.None);
        }

        _registry.Adopt(device, ChannelPlan.Empty);
        await device.DisconnectAsync();

        _registry.Get(TestIds.Of("AA")).Should().NotBeNull("the session removes adopted entries itself, it needs them to clean up leases");
    }

    [Fact]
    public async Task Service_ForwardsTheNullDeviceAndAllOtherCalls()
    {
        var nothing = new Moq.Mock<IBluetoothLEService>();
        nothing.Setup(s => s.GetKnownDeviceAsync("ZZ")).Returns(Task.FromResult<IBluetoothLEDevice?>(null));
        nothing.Setup(s => s.IsBluetoothOnAsync()).Returns(Task.FromResult(true));
        var service = new GatedBluetoothLEService(nothing.Object, _registry, new FixedProfileLookup(null), _clock);

        (await service.GetKnownDeviceAsync("ZZ")).Should().BeNull();
        (await service.IsBluetoothOnAsync()).Should().BeTrue();
        _registry.Get(TestIds.Of("ZZ")).Should().BeNull();
    }

    [Fact]
    public async Task Write_NullCharacteristic_IsForwardedWithoutAnyException()
    {
        // A failed connect leaves the device without a write characteristic: the write must reach the inner device
        // unchanged and must not throw, not even a first-chance exception that is caught later (it stops debuggers).
        var (device, fake) = await ConnectedAsync();
        var nullReferences = new List<string>();
        void OnFirstChance(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
        {
            // the handler is process wide: only count exceptions thrown by the code under test
            if (e.Exception is NullReferenceException && e.Exception.StackTrace?.Contains(nameof(GatedBluetoothLEDevice)) == true)
            {
                lock (nullReferences)
                {
                    nullReferences.Add(e.Exception.StackTrace);
                }
            }
        }

        AppDomain.CurrentDomain.FirstChanceException += OnFirstChance;
        try
        {
            var ok = await device.WriteNoResponseAsync(null!, Ascii("T002W"), CancellationToken.None);
            var okWithResponse = await device.WriteAsync(null!, Ascii("T002W"), CancellationToken.None);

            ok.Should().BeTrue();
            okWithResponse.Should().BeTrue();
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= OnFirstChance;
        }

        nullReferences.Should().BeEmpty();
        fake.Writes.Should().HaveCount(2);
    }
}
