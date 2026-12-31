// Tests of advertising while a discovery runs: the controller refuses non-connectable data while LE scan is enabled, so the
// management transport falls back to connectable instances for the duration of the scan and returns afterwards.
using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.Linux.Bluetooth;
using BrickController2.PlatformServices.BluetoothLE;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Tests;

/// <summary>
/// The management transport against a kernel that rejects non-connectable data while a scan runs.
/// </summary>
public class ScanAdvertisingTests
{
    private const ushort Company = 0xFFF0; // a whitened family: no Flags field, so the instance is "plain"
    private const int Instance = 5;

    /// <summary>
    /// Builds the transport with a hand driven clock and without timer thread.
    /// </summary>
    private static (MgmtAdvertisingTransport Transport, KernelLikeMgmtChannel Kernel, Func<TimeSpan> Clock, Action<double> Advance) Create(bool reportsScanEvents)
    {
        var kernel = new KernelLikeMgmtChannel { ReportsScanEvents = reportsScanEvents };
        var now = TimeSpan.FromSeconds(100);
        var transport = MgmtAdvertisingTransport.TryCreate(kernel, 0, () => now, runTimer: false)!;
        return (transport, kernel, () => now, seconds =>
        {
            now += TimeSpan.FromSeconds(seconds);
            kernel.Elapse(seconds);
        });
    }

    private static Task Set(MgmtAdvertisingTransport transport, byte value, int instance = Instance)
        => transport.SetAsync(instance, Company, [value], AdvertisingInterval.Min, TxPowerLevel.Max);

    [Fact]
    public async Task ATelegramGoesOutWhileAScanRunsWithoutTheRetryDelay()
    {
        var (transport, kernel, _, _) = Create(reportsScanEvents: false);
        await Set(transport, 1);
        kernel.Scanning = true;

        var watch = Stopwatch.StartNew();
        await Set(transport, 2);
        await Set(transport, 3);
        watch.Stop();

        kernel.OnAir.Should().Contain(Instance);
        kernel.ConnectableInstances.Should().Contain(Instance);
        kernel.ScanFailures.Should().Be(1, "only the first attempt is refused, the next updates are sent connectable at once");
        watch.ElapsedMilliseconds.Should().BeLessThan(80, "no 100 ms retry per telegram");
    }

    [Fact]
    public async Task AScanThatStartsInTheMiddleOfADriveKeepsTheMotorTelegramsFlowing()
    {
        var (transport, kernel, _, _) = Create(reportsScanEvents: false);
        for (byte i = 0; i < 3; i++)
        {
            await Set(transport, i);
        }

        kernel.ConnectableInstances.Should().BeEmpty();
        kernel.Scanning = true;
        for (byte i = 3; i < 8; i++)
        {
            await Set(transport, i);
            kernel.OnAir.Should().Contain(Instance, $"update {i} must be on air");
        }

        kernel.Active.Should().Contain(Instance);
    }

    [Fact]
    public async Task TheInstanceReturnsToNonConnectableAfterTheScanWhenNoEventsAreSeen()
    {
        var (transport, kernel, _, advance) = Create(reportsScanEvents: false);
        kernel.Scanning = true;
        await Set(transport, 1);
        kernel.ConnectableInstances.Should().Contain(Instance);

        // within the keep-alive interval no probe is made (no extra failing command per telegram)
        advance(0.2);
        await Set(transport, 2);
        kernel.ScanFailures.Should().Be(1);

        kernel.Scanning = false;
        advance(1.0);
        await Set(transport, 3);

        kernel.ConnectableInstances.Should().BeEmpty();
        kernel.OnAir.Should().Contain(Instance);
    }

    [Fact]
    public async Task AProbeThatStillFailsKeepsTheInstanceConnectableAndOnAir()
    {
        // a scan of another program stays invisible: the probe once per interval fails and falls back at once
        var (transport, kernel, _, advance) = Create(reportsScanEvents: false);
        kernel.Scanning = true;
        await Set(transport, 1);

        advance(1.1);
        await Set(transport, 2);

        kernel.ScanFailures.Should().Be(2);
        kernel.ConnectableInstances.Should().Contain(Instance);
        kernel.OnAir.Should().Contain(Instance);
    }

    [Fact]
    public async Task WithScanEventsTheReturnComesAtOnceAndAKnownControllerNeverFailsAgain()
    {
        var (transport, kernel, _, advance) = Create(reportsScanEvents: true);
        kernel.Scanning = true;
        await Set(transport, 1);
        kernel.ScanFailures.Should().Be(1, "the first scan teaches the transport");

        kernel.Scanning = false;
        advance(0.01); // far below the keep-alive interval
        await Set(transport, 2);
        kernel.ConnectableInstances.Should().BeEmpty("the scan ended, the next telegram is non-connectable again");

        kernel.Scanning = true; // second scan
        await Set(transport, 3);
        kernel.ScanFailures.Should().Be(1, "the connectable flag is used straight away while a scan is reported");
        kernel.OnAir.Should().Contain(Instance);
    }

    [Fact]
    public async Task TheKeepAliveRefreshesThroughTheSamePathSoTheInstanceSurvivesTheKernelTimeout()
    {
        var (transport, kernel, _, advance) = Create(reportsScanEvents: false);
        await Set(transport, 1);
        kernel.Scanning = true;

        for (var tick = 0; tick < 8; tick++)
        {
            advance(1.0);
            transport.KeepAliveOnce();
        }

        kernel.Expired.Should().BeEmpty();
        kernel.Active.Should().Contain(Instance);
        kernel.OnAir.Should().Contain(Instance);
        kernel.ConnectableInstances.Should().Contain(Instance);
    }

    [Fact]
    public async Task StoppingDuringAScanRemovesTheInstanceAndNothingRecreatesIt()
    {
        var (transport, kernel, _, advance) = Create(reportsScanEvents: false);
        kernel.Scanning = true;
        await Set(transport, 1);

        await transport.RemoveAsync(Instance);
        advance(1.0);
        transport.KeepAliveOnce().Should().Be(0);

        kernel.Active.Should().BeEmpty();
        kernel.OnAir.Should().BeEmpty();
        kernel.ConnectableInstances.Should().BeEmpty();
    }

    [Fact]
    public async Task ARefreshRestartsAnInstanceThatStoppedBecauseACentralConnected()
    {
        var (transport, kernel, _, advance) = Create(reportsScanEvents: false);
        kernel.Scanning = true;
        await Set(transport, 1);

        kernel.CentralConnects(Instance);
        kernel.OnAir.Should().BeEmpty();
        advance(1.0);
        transport.KeepAliveOnce().Should().Be(1);

        kernel.OnAir.Should().Contain(Instance);
    }

    [Fact]
    public async Task SeveralInstancesFollowTheModeWithTheirNextCommand()
    {
        var (transport, kernel, _, _) = Create(reportsScanEvents: false);
        await Set(transport, 1, 4);
        await Set(transport, 1, 5);
        kernel.Scanning = true;

        await Set(transport, 2, 4);
        await Set(transport, 2, 5);

        kernel.OnAir.Should().BeEquivalentTo([4, 5]);
    }

    [Fact]
    public async Task WithoutIntervalSupportAddAdvertisingCarriesTheConnectableFlag()
    {
        var kernel = new KernelLikeMgmtChannel();
        var features = new MgmtAdvertisingFeatures(0x0F, 31, 5);
        var transport = new MgmtAdvertisingTransport(kernel, 0, features, runTimer: false);
        kernel.Scanning = true;

        await Set(transport, 1);

        kernel.SentFlags.Should().Equal(0u, 1u);
        kernel.OnAir.Should().Contain(Instance);
    }

    [Fact]
    public async Task OtherFailuresAreStillRetriedAndNotMistakenForAScan()
    {
        var channel = new FakeMgmtChannel { FeatureBytes = [0x0F, 0x00, 0x00, 0x00, 31, 31, 3, 0] };
        var transport = MgmtAdvertisingTransport.TryCreate(channel, 0, runTimer: false)!;
        channel.Sent.Clear();
        channel.FailWithStatus = 0x0F; // not powered

        var act = () => Set(transport, 1, 3);

        await act.Should().ThrowAsync<MgmtCommandException>();
        channel.Sent.Should().HaveCount(1, "only 'Failed' triggers the connectable repetition");
    }

    [Fact]
    public void ADiscoveringEventIsDecoded()
    {
        byte[] packet = [0x13, 0x00, 0x01, 0x00, 0x02, 0x00, 0x07, 0x01];

        MgmtProtocol.ParseDiscovering(packet).Should().Be(((ushort)1, true));
        MgmtProtocol.ParseDiscovering([0x13, 0x00, 0x00, 0x00, 0x02, 0x00, 0x07, 0x00]).Should().Be(((ushort)0, false));
        MgmtProtocol.ParseDiscovering([0x12, 0x00, 0x00, 0x00, 0x02, 0x00, 0x07, 0x01]).Should().BeNull();
        MgmtProtocol.ParseDiscovering([0x13, 0x00, 0x00, 0x00]).Should().BeNull();
    }

    [Fact]
    public async Task TheSocketChannelFollowsTheScanStateFromTheEvents()
    {
        var socket = new FakeKernelSocket();
        using var channel = new MgmtSocketChannel(socket, drainInterval: null);

        socket.Enqueue(DiscoveringEvent(0, true));
        channel.DrainOnce();
        channel.IsDiscovering(0).Should().BeTrue();
        channel.IsDiscovering(1).Should().BeFalse("another controller");

        socket.Enqueue(DiscoveringEvent(0, false));
        channel.DrainOnce();
        channel.IsDiscovering(0).Should().BeFalse();
        await Task.CompletedTask;
    }

    [Fact]
    public void AScanEventThatArrivesBeforeTheReplyIsNotLost()
    {
        var socket = new FakeKernelSocket();
        using var channel = new MgmtSocketChannel(socket, drainInterval: null);
        socket.Enqueue(DiscoveringEvent(0, true));
        socket.Enqueue(FakeKernelSocket.Complete(MgmtProtocol.OpReadVersion, 0, 1, 2));

        // the command drains first, so the event is noted there; the reply of the older command is skipped as stale
        channel.Execute(MgmtProtocol.Command(MgmtProtocol.OpReadVersion, MgmtProtocol.NoController, []), MgmtProtocol.OpReadVersion);

        channel.IsDiscovering(0).Should().BeTrue();
    }

    private static byte[] DiscoveringEvent(ushort controller, bool discovering)
    {
        var packet = new byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(packet, MgmtProtocol.EventDiscovering);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2), controller);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(4), 2);
        packet[6] = 7; // address type LE public + random
        packet[7] = discovering ? (byte)1 : (byte)0;
        return packet;
    }
}

/// <summary>
/// The shaper on one hardware set while a discovery runs (the controller refuses non-connectable data during LE scan).
/// </summary>
public class ShaperDuringScanTests
{
    private static (LinuxBluetoothLEService Service, KernelLikeMgmtChannel Kernel) Create()
    {
        var kernel = new KernelLikeMgmtChannel();
        var transport = MgmtAdvertisingTransport.TryCreate(kernel, 0, runTimer: false)!;
        var service = new LinuxBluetoothLEService(new FakeBlueZClient(), "hci0", () => Task.FromResult<IAdvertisingTransport?>(transport),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<LinuxBluetoothLEService>.Instance, true, 1);
        return (service, kernel);
    }

    /// <summary>
    /// Waits until a payload that ends with the given data has been accepted by the "controller".
    /// </summary>
    private static async Task<bool> WaitForPayload(KernelLikeMgmtChannel kernel, params byte[] tail)
    {
        for (var i = 0; i < 100; i++)
        {
            lock (kernel.Payloads)
            {
                if (kernel.Payloads.ToArray().Any(p => p.AsSpan().EndsWith(tail)))
                {
                    return true;
                }
            }

            await Task.Delay(50);
        }

        return false;
    }

    /// <summary>
    /// Polls (every 20 ms, up to <paramref name="timeoutMs"/>) until the condition holds. The shaper releases the slot of a
    /// stopped stream asynchronously on its pump, so a state check right after the stop would race it.
    /// </summary>
    private static async Task<bool> WaitUntil(Func<bool> condition, int timeoutMs = 3000)
    {
        for (var waited = 0; waited < timeoutMs; waited += 20)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(20);
        }

        return condition();
    }

    [Fact]
    public async Task AMotorTelegramKeepsFlowingWhenAScanStartsAndAfterItEnds()
    {
        var (service, kernel) = Create();
        var stream = service.CreateBluetoothLEAdvertiserDevice()!;
        await stream.StartAdvertiseAsync(AdvertisingInterval.Min, TxPowerLevel.Max, 0xFFF0, [0x01]);
        (await WaitForPayload(kernel, 0x01)).Should().BeTrue();

        kernel.Scanning = true;
        await stream.UpdateAdvertisedDataAsync(0xFFF0, [0x02]);
        (await WaitForPayload(kernel, 0x02)).Should().BeTrue("the update must reach the air while the scan runs");
        kernel.ConnectableInstances.Should().NotBeEmpty();

        kernel.Scanning = false;
        await Task.Delay(1200); // beyond the keep-alive interval, the shaper re-sends the held telegram
        await stream.UpdateAdvertisedDataAsync(0xFFF0, [0x03]);
        (await WaitForPayload(kernel, 0x03)).Should().BeTrue();
        kernel.ConnectableInstances.Should().BeEmpty("back to non-connectable after the scan");

        await stream.StopAdvertiseAsync();
        (await WaitUntil(() => kernel.Active.Count == 0)).Should().BeTrue("the slot is released after the stop");
        stream.Dispose();
    }

    [Fact]
    public async Task SeveralStreamsOnOneSetAllReachTheAirDuringAScan()
    {
        var (service, kernel) = Create();
        kernel.Scanning = true;
        var streams = Enumerable.Range(0, 3).Select(_ => service.CreateBluetoothLEAdvertiserDevice()!).ToArray();

        for (var i = 0; i < streams.Length; i++)
        {
            await streams[i].StartAdvertiseAsync(AdvertisingInterval.Min, TxPowerLevel.Max, (ushort)(0xFFF0 + i), [(byte)(0x10 * (i + 1))]);
        }

        (await WaitForPayload(kernel, 0x10)).Should().BeTrue();
        (await WaitForPayload(kernel, 0x20)).Should().BeTrue();
        (await WaitForPayload(kernel, 0x30)).Should().BeTrue();
        kernel.Active.Should().HaveCount(1, "one hardware set");
        foreach (var stream in streams)
        {
            stream.Dispose();
        }
    }

    [Fact]
    public async Task TheScanTelegramOfACaDARev1CarGoesOutWhileTheScanRuns()
    {
        var (service, kernel) = Create();
        var motor = service.CreateBluetoothLEAdvertiserDevice()!;
        await motor.StartAdvertiseAsync(AdvertisingInterval.Min, TxPowerLevel.Max, 0xFFF0, [0x01]);
        kernel.Scanning = true;

        // what the discovery of the CaDA device manager advertises: an 18 byte telegram of company 0xC200
        var scanTelegram = Enumerable.Range(0xA0, 18).Select(i => (byte)i).ToArray();
        var scanStream = service.CreateBluetoothLEAdvertiserDevice()!;
        await scanStream.StartAdvertiseAsync(AdvertisingInterval.Min, TxPowerLevel.Max, 0xC200, scanTelegram);

        (await WaitForPayload(kernel, scanTelegram)).Should().BeTrue("the car answers only when it hears the scan telegram");
        motor.Dispose();
        scanStream.Dispose();
    }

    [Fact]
    public async Task OneFailureRunIsLoggedOnceNotOncePerCommand()
    {
        var transport = new ScriptedTransport();
        var logger = new CountingLogger();
        using var slot = new LinuxAdvertisingSlot(transport, new AdvertisingInstancePool(), logger);
        await slot.StartAdvertisingForTest();
        transport.FailSets = new MgmtCommandException(MgmtProtocol.OpAddExtAdvData, 0x03);

        for (var i = 0; i < 5; i++)
        {
            await slot.UpdateAsync(0xFFF0, [(byte)i]);
        }

        logger.Warnings.Should().Be(1);
        transport.FailSets = null;
        await slot.UpdateAsync(0xFFF0, [9]);
        logger.Informations.Should().Be(1, "one line that it works again");
        transport.FailSets = new MgmtCommandException(MgmtProtocol.OpAddExtAdvData, 0x03);
        await slot.UpdateAsync(0xFFF0, [10]);
        logger.Warnings.Should().Be(2, "a new run is announced again");
    }

    /// <summary>
    /// Counts warnings and informations.
    /// </summary>
    private sealed class CountingLogger : Microsoft.Extensions.Logging.ILogger
    {
        public int Warnings { get; private set; }

        public int Informations { get; private set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Warnings += logLevel == Microsoft.Extensions.Logging.LogLevel.Warning ? 1 : 0;
            Informations += logLevel == Microsoft.Extensions.Logging.LogLevel.Information ? 1 : 0;
            exception.Should().BeNull("failures are logged without a stack trace");
        }
    }
}

/// <summary>
/// Helper of the slot tests.
/// </summary>
internal static class SlotTestExtensions
{
    /// <summary>
    /// Starts the slot with a fixed telegram of a whitened family.
    /// </summary>
    public static Task<bool> StartAdvertisingForTest(this LinuxAdvertisingSlot slot)
        => slot.StartAsync(AdvertisingInterval.Min, TxPowerLevel.Max, 0xFFF0, [0]);
}
