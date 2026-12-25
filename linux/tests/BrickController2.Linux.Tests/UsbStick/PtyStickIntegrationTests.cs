// The whole chain on a pseudo terminal: UsbStickConnection -> LinuxSerialStickTransport -> pty -> fake stick firmware.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.Linux.UsbStick;
using BrickController2.PlatformServices.BluetoothLE.UsbStick;
using BrickController2.Tests.PlatformServices.BluetoothLE.UsbStick;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BrickController2.Linux.Tests.UsbStick;

public sealed class PtyStickIntegrationTests
{
    private sealed class PtyLocator(string path) : IStickLocator
    {
        public IEnumerable<IStickTransport> EnumerateCandidates() { yield return new LinuxSerialStickTransport(path); }

        public IReadOnlyList<string> ListCandidatePortNames() => [path];
    }

    /// <summary>
    /// Plays the stick: bytes the host writes go into the fake firmware, what the firmware answers is written back into the pty.
    /// </summary>
    private static (FakeStickDevice Device, CancellationTokenSource Stop) StartFirmware(PtyPair pty)
    {
        var device = new FakeStickDevice(new ManualTimeProvider(), 5);
        var link = new FakeStickTransport("pty", device);
        link.DataReceived += pty.Write;
        link.Open();
        var stop = new CancellationTokenSource();
        _ = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                var bytes = pty.Read(50);
                if (bytes.Length > 0)
                {
                    device.OnBytesFromHost(bytes);
                }
            }
        });
        return (device, stop);
    }

    [Fact]
    public async Task HelloSetStartAndKeepAliveWorkOverARealTty()
    {
        using var pty = new PtyPair();
        var (device, stop) = StartFirmware(pty);
        using var connection = new UsbStickConnection(new PtyLocator(pty.SlavePath), NullLogger<UsbStickConnection>.Instance);

        (await connection.TryConnectAsync(forceProbe: true)).Should().BeTrue();
        connection.Info!.MaxSets.Should().Be(5);
        var lease = connection.TryAcquireLease()!;
        await lease.StartAsync(32, 127, 0xFF00, [1, 2, 3]);

        device.Sets.Should().ContainKey(0);
        await Task.Delay(600);
        device.Requests(StickProtocol.TypePing).Should().NotBeEmpty("the keep-alive PINGs reach the firmware through the tty");
        device.ParseErrors.Should().Be(0);

        lease.Dispose();
        stop.Cancel();
    }

    [Fact]
    public async Task PullingTheCableMarksTheStickLost()
    {
        using var pty = new PtyPair();
        var (_, stop) = StartFirmware(pty);
        using var connection = new UsbStickConnection(new PtyLocator(pty.SlavePath), NullLogger<UsbStickConnection>.Instance);
        await connection.TryConnectAsync(forceProbe: true);
        using var lease = connection.TryAcquireLease()!;

        stop.Cancel();
        pty.CloseMaster();

        (await StickRig.UntilAsync(() => connection.Status.State == UsbStickState.Lost)).Should().BeTrue();
    }
}
