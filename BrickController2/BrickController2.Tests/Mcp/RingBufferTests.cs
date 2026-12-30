using System.Linq;
using System.Threading.Tasks;
using BrickController2.McpServer.Diagnostics;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.Mcp;

public class RingBufferTests
{
    [Fact]
    public void Append_AssignsIncreasingSequenceNumbersStartingAtOne()
    {
        var buffer = new RingBuffer<string>(5);

        buffer.Append("a").Should().Be(1);
        buffer.Append("b").Should().Be(2);

        buffer.Count.Should().Be(2);
        buffer.NextSeq.Should().Be(3);
        buffer.OldestSeq.Should().Be(1);
    }

    [Fact]
    public void ReadSince_ZeroReturnsEverythingOldestFirst()
    {
        var buffer = new RingBuffer<int>(5);
        for (var i = 1; i <= 3; i++) buffer.Append(i);

        var result = buffer.ReadSince(0, 10);

        result.Entries.Select(e => e.Item).Should().Equal(1, 2, 3);
        result.NextCursor.Should().Be(4);
        result.Dropped.Should().Be(0);
    }

    [Fact]
    public void ReadSince_NextCursorReturnsOnlyNewEntries()
    {
        var buffer = new RingBuffer<int>(5);
        buffer.Append(1);
        var first = buffer.ReadSince(0, 10);
        buffer.Append(2);

        var second = buffer.ReadSince(first.NextCursor, 10);

        second.Entries.Select(e => e.Item).Should().Equal(2);
    }

    [Fact]
    public void Append_WhenFull_OverwritesOldestAndReportsDropped()
    {
        var buffer = new RingBuffer<int>(3);
        for (var i = 1; i <= 5; i++) buffer.Append(i);

        var result = buffer.ReadSince(1, 10);

        result.Entries.Select(e => e.Item).Should().Equal(3, 4, 5);
        result.OldestSeq.Should().Be(3);
        result.Dropped.Should().Be(2);
        buffer.Count.Should().Be(3);
    }

    [Fact]
    public void ReadSince_Zero_NeverReportsDropped()
    {
        var buffer = new RingBuffer<int>(2);
        for (var i = 1; i <= 10; i++) buffer.Append(i);

        buffer.ReadSince(0, 10).Dropped.Should().Be(0);
    }

    [Fact]
    public void ReadSince_MaxLimitsEntriesAndCursorContinuesRightAfter()
    {
        var buffer = new RingBuffer<int>(10);
        for (var i = 1; i <= 5; i++) buffer.Append(i);

        var page1 = buffer.ReadSince(0, 2);
        var page2 = buffer.ReadSince(page1.NextCursor, 2);

        page1.Entries.Select(e => e.Item).Should().Equal(1, 2);
        page2.Entries.Select(e => e.Item).Should().Equal(3, 4);
        page2.NextCursor.Should().Be(5);
    }

    [Fact]
    public void ReadSince_FilterSkipsEntriesButCursorMovesPastThem()
    {
        var buffer = new RingBuffer<int>(10);
        for (var i = 1; i <= 5; i++) buffer.Append(i);

        var result = buffer.ReadSince(0, 10, i => i % 2 == 0);

        result.Entries.Select(e => e.Item).Should().Equal(2, 4);
        result.NextCursor.Should().Be(6);
    }

    [Fact]
    public void ReadSince_CursorFromTheFuture_StartsOver()
    {
        var buffer = new RingBuffer<int>(5);
        buffer.Append(1);

        var result = buffer.ReadSince(9999, 10);

        result.Entries.Should().HaveCount(1);
    }

    [Fact]
    public void Clear_RemovesEntriesButKeepsSequenceNumbers()
    {
        var buffer = new RingBuffer<int>(5);
        buffer.Append(1);
        buffer.Append(2);

        buffer.Clear().Should().Be(2);
        buffer.Append(3).Should().Be(3);

        buffer.ReadSince(0, 10).Entries.Single().Seq.Should().Be(3);
    }

    [Fact]
    public void Resize_KeepsNewestEntries()
    {
        var buffer = new RingBuffer<int>(5);
        for (var i = 1; i <= 5; i++) buffer.Append(i);

        buffer.Resize(2);

        buffer.Capacity.Should().Be(2);
        buffer.ReadSince(0, 10).Entries.Select(e => e.Item).Should().Equal(4, 5);
        buffer.Append(6);
        buffer.ReadSince(0, 10).Entries.Select(e => e.Item).Should().Equal(5, 6);
    }

    [Fact]
    public async Task ConcurrentWritersAndReaders_KeepConsistency()
    {
        var buffer = new RingBuffer<int>(50);
        var writers = Enumerable.Range(0, 4).Select(w => Task.Run(() =>
        {
            for (var i = 0; i < 1000; i++) buffer.Append(i);
        })).ToArray();
        var reader = Task.Run(() =>
        {
            long cursor = 0;
            for (var i = 0; i < 500; i++)
            {
                var result = buffer.ReadSince(cursor, 20);
                // Sequence numbers inside one read are strictly increasing.
                result.Entries.Select(e => e.Seq).Should().BeInAscendingOrder();
                cursor = result.NextCursor;
            }
        });

        await Task.WhenAll(writers.Append(reader));

        buffer.NextSeq.Should().Be(4001);
        buffer.Count.Should().Be(50);
    }
}
