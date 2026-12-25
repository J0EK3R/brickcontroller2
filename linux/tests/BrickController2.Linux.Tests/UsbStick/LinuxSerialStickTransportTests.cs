// Tests of the Linux serial transport on a pseudo terminal (no hardware needed).
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.Linux.UsbStick;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Tests.UsbStick;

public sealed class LinuxSerialStickTransportTests
{
    private static async Task<bool> WaitAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(25);
        }

        return condition();
    }

    [Fact]
    public async Task BytesFlowBothWays()
    {
        using var pty = new PtyPair();
        using var transport = new LinuxSerialStickTransport(pty.SlavePath);
        var received = new ConcurrentQueue<byte>();
        transport.DataReceived += data => { foreach (var b in data) { received.Enqueue(b); } };
        transport.Open();

        pty.Write([1, 2, 3, 4]);
        (await WaitAsync(() => received.Count == 4)).Should().BeTrue();
        received.ToArray().Should().Equal(1, 2, 3, 4);

        await transport.WriteAsync(new byte[] { 9, 8, 7 }, CancellationToken.None);
        pty.Read(2000).Should().Equal(9, 8, 7);
    }

    [Fact]
    public async Task UnpluggedDeviceIsReportedOnce()
    {
        using var pty = new PtyPair();
        using var transport = new LinuxSerialStickTransport(pty.SlavePath);
        var disconnects = 0;
        transport.Disconnected += () => Interlocked.Increment(ref disconnects);
        transport.Open();

        pty.CloseMaster();

        (await WaitAsync(() => disconnects > 0)).Should().BeTrue();
        await Task.Delay(300);
        disconnects.Should().Be(1);
    }

    [Fact]
    public async Task IntentionalCloseIsNotADisconnect()
    {
        using var pty = new PtyPair();
        var transport = new LinuxSerialStickTransport(pty.SlavePath);
        var disconnects = 0;
        transport.Disconnected += () => Interlocked.Increment(ref disconnects);
        transport.Open();

        transport.Close();
        pty.CloseMaster();
        await Task.Delay(300);

        disconnects.Should().Be(0);
    }

    [Fact]
    public void OpeningAMissingDeviceThrows()
    {
        using var transport = new LinuxSerialStickTransport("/dev/does-not-exist-bc2");

        var open = transport.Open;

        open.Should().Throw<System.IO.IOException>();
    }

    [Fact]
    public async Task WriteAfterUnplugFails()
    {
        using var pty = new PtyPair();
        using var transport = new LinuxSerialStickTransport(pty.SlavePath);
        transport.Open();
        pty.CloseMaster();
        await Task.Delay(300);

        var write = async () => await transport.WriteAsync(new byte[] { 1 }, CancellationToken.None);

        await write.Should().ThrowAsync<System.IO.IOException>();
    }
}
