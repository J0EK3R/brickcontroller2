// Tests of MgmtSocketChannel against a scripted fake kernel socket: full receive buffer, long event queues, stale replies,
// ENOMEM on write, idle drain and dispose.
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using BrickController2.Linux.Bluetooth;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Tests;

/// <summary>
/// A fake management socket: a bounded receive queue like the kernel's, a command handler that produces replies, and
/// scripted write failures.
/// </summary>
internal sealed class FakeKernelSocket : IMgmtSocketApi
{
    private const int Enomem = 12;
    private readonly object _lock = new();
    private readonly Queue<byte[]> _inbox = new();

    /// <summary>
    /// How many packets the receive queue holds before the kernel cannot queue a reply any more.
    /// </summary>
    public int Capacity { get; set; } = 100;

    /// <summary>
    /// Number of the next writes that fail with this errno (the command is not executed unless <see cref="ExecuteOnFailure"/>).
    /// </summary>
    public int FailingWrites { get; set; }

    /// <summary>
    /// The errno of the failing writes.
    /// </summary>
    public int FailureErrno { get; set; } = Enomem;

    /// <summary>
    /// When a write fails with ENOMEM the kernel has usually run the command already (only its reply was lost).
    /// </summary>
    public bool ExecuteOnFailure { get; set; } = true;

    /// <summary>
    /// False: commands are never answered.
    /// </summary>
    public bool Answers { get; set; } = true;

    /// <summary>
    /// Events that arrive together with every reply (before it).
    /// </summary>
    public int EventsBeforeReply { get; set; }

    public int Writes { get; private set; }

    public int Executed { get; private set; }

    public int Receives { get; private set; }

    public bool Disposed { get; private set; }

    public int Queued
    {
        get
        {
            lock (_lock)
            {
                return _inbox.Count;
            }
        }
    }

    /// <summary>
    /// Puts a packet into the receive queue; false when the queue is full (the kernel drops it).
    /// </summary>
    public bool Enqueue(byte[] packet)
    {
        lock (_lock)
        {
            if (_inbox.Count >= Capacity)
            {
                return false;
            }

            _inbox.Enqueue(packet);
            return true;
        }
    }

    /// <summary>
    /// A "Device Found"-like event nobody asked for.
    /// </summary>
    public static byte[] Event() => Packet(0x0012, 0, [1, 2, 3, 4]);

    /// <summary>
    /// A Command Complete event.
    /// </summary>
    public static byte[] Complete(ushort opcode, byte status, params byte[] parameters)
    {
        var body = new byte[3 + parameters.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(body, opcode);
        body[2] = status;
        parameters.CopyTo(body, 3);
        return Packet(0x0001, 0, body);
    }

    private static byte[] Packet(ushort eventCode, ushort index, byte[] body)
    {
        var packet = new byte[6 + body.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(packet, eventCode);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2), index);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(4), (ushort)body.Length);
        body.CopyTo(packet, 6);
        return packet;
    }

    /// <inheritdoc />
    public int Write(byte[] packet)
    {
        lock (_lock)
        {
            Writes++;
            var fails = FailingWrites > 0;
            if (fails)
            {
                FailingWrites--;
            }

            if (!fails || ExecuteOnFailure)
            {
                Executed++;
                var opcode = BinaryPrimitives.ReadUInt16LittleEndian(packet);
                for (var i = 0; i < EventsBeforeReply; i++)
                {
                    EnqueueLocked(Event());
                }

                if (Answers)
                {
                    EnqueueLocked(Complete(opcode, 0, (byte)Executed));
                }
            }

            return fails ? -FailureErrno : packet.Length;
        }
    }

    private void EnqueueLocked(byte[] packet)
    {
        if (_inbox.Count < Capacity)
        {
            _inbox.Enqueue(packet);
        }
    }

    /// <inheritdoc />
    public int Receive(byte[] buffer, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            lock (_lock)
            {
                Receives++;
                if (_inbox.Count > 0)
                {
                    var packet = _inbox.Dequeue();
                    packet.CopyTo(buffer, 0);
                    return packet.Length;
                }
            }

            if (watch.Elapsed >= timeout)
            {
                return 0;
            }

            Thread.Sleep(2);
        }
    }

    /// <inheritdoc />
    public void Dispose() => Disposed = true;
}

public class MgmtSocketChannelTests
{
    private const ushort Opcode = 0x003E; // any opcode: the fake answers with the one it is sent
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(300);

    private static byte[] Command() => MgmtProtocol.Command(Opcode, 0, []);

    private static MgmtSocketChannel Channel(FakeKernelSocket kernel, TimeSpan? drain = null) => new(kernel, Short, drain);

    [Fact]
    public void ACommandWorksWhenTheReceiveBufferIsFull()
    {
        var kernel = new FakeKernelSocket { Capacity = 50 };
        while (kernel.Enqueue(FakeKernelSocket.Event()))
        {
            // the app was idle for hours: the queue is full and the kernel could not queue a reply
        }

        using var channel = Channel(kernel);

        var reply = channel.Execute(Command(), Opcode);

        reply.Status.Should().Be(0);
        kernel.Writes.Should().Be(1);
    }

    [Fact]
    public void MoreThanSixtyFourQueuedEventsBeforeTheReplyAreSkipped()
    {
        var kernel = new FakeKernelSocket { Capacity = 1000, EventsBeforeReply = 300 };
        using var channel = Channel(kernel);

        var reply = channel.Execute(Command(), Opcode);

        reply.Opcode.Should().Be(Opcode);
        reply.Status.Should().Be(0);
    }

    [Fact]
    public void AStaleReplyWithTheSameOpcodeIsNotTakenForTheNewReply()
    {
        var kernel = new FakeKernelSocket();
        kernel.Enqueue(FakeKernelSocket.Complete(Opcode, 0x0D)); // late answer of an earlier command: Invalid Parameters
        using var channel = Channel(kernel);

        var reply = channel.Execute(Command(), Opcode);

        reply.Status.Should().Be(0);
        reply.Parameters.Should().Equal(1); // the parameter the fake puts into the reply of the first executed command
    }

    [Fact]
    public void ENoMemOnWriteIsRepeatedAfterDraining()
    {
        var kernel = new FakeKernelSocket { FailingWrites = 1 };
        using var channel = Channel(kernel);

        var reply = channel.Execute(Command(), Opcode);

        reply.Status.Should().Be(0);
        kernel.Writes.Should().Be(2);
        kernel.Executed.Should().Be(2, "the kernel ran the first one too; the repeat is harmless for the idempotent advertising commands");
        reply.Parameters.Should().Equal(2); // the reply of the repeat, not the lost one of the first write
    }

    [Fact]
    public void ENoMemThatNeverGoesAwayEndsWithAnErrorAfterFewAttempts()
    {
        var kernel = new FakeKernelSocket { FailingWrites = int.MaxValue };
        using var channel = Channel(kernel);

        var act = () => channel.Execute(Command(), Opcode);

        act.Should().Throw<InvalidOperationException>().WithMessage("*errno 12*");
        kernel.Writes.Should().Be(4);
    }

    [Fact]
    public void OtherWriteErrorsAreNotRepeated()
    {
        var kernel = new FakeKernelSocket { FailingWrites = int.MaxValue, FailureErrno = 1 };
        using var channel = Channel(kernel);

        var act = () => channel.Execute(Command(), Opcode);

        act.Should().Throw<InvalidOperationException>().WithMessage("*errno 1");
        kernel.Writes.Should().Be(1);
    }

    [Fact]
    public void NoReplyEndsWithATimeoutAtTheDeadline()
    {
        var kernel = new FakeKernelSocket { Answers = false, Capacity = 100000, EventsBeforeReply = 5 };
        using var channel = Channel(kernel);
        var watch = Stopwatch.StartNew();

        var act = () => channel.Execute(Command(), Opcode);

        act.Should().Throw<TimeoutException>();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void TheIdleDrainEmptiesTheQueueWithoutACommand()
    {
        var kernel = new FakeKernelSocket();
        for (var i = 0; i < 80; i++)
        {
            kernel.Enqueue(FakeKernelSocket.Event());
        }

        using var channel = Channel(kernel, TimeSpan.FromMilliseconds(10));

        SpinWait.SpinUntil(() => kernel.Queued == 0, TimeSpan.FromSeconds(3)).Should().BeTrue();
    }

    [Fact]
    public void TheIdleDrainNeverStealsTheReplyOfACommand()
    {
        var kernel = new FakeKernelSocket { EventsBeforeReply = 3 };
        using var channel = Channel(kernel, TimeSpan.FromMilliseconds(1));

        for (var i = 1; i <= 60; i++)
        {
            channel.Execute(Command(), Opcode).Parameters.Should().Equal((byte)i);
        }
    }

    [Fact]
    public void DisposeStopsTheDrainAndClosesTheSocket()
    {
        var kernel = new FakeKernelSocket();
        var channel = Channel(kernel, TimeSpan.FromMilliseconds(5));
        Thread.Sleep(50);

        channel.Dispose();
        var receives = kernel.Receives;
        Thread.Sleep(100);

        kernel.Disposed.Should().BeTrue();
        kernel.Receives.Should().Be(receives, "the drain thread has ended");
        channel.Invoking(c => c.Execute(Command(), Opcode)).Should().Throw<ObjectDisposedException>();
        channel.Dispose(); // twice is fine
    }
}
