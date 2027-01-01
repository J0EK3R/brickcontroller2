// RetiredGattTrackerTests.cs
//
// Unit tests of the decision logic for retired GATT clients (cancelled connects).

using BrickController2.PlatformServices.BluetoothLE;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.PlatformServices.BluetoothLE;

public class RetiredGattTrackerTests
{
    /// <summary>
    /// Stand-in for a native GATT client handle.
    /// </summary>
    private sealed class Handle;

    private readonly RetiredGattTracker<Handle> _tracker = new();

    [Fact]
    public void Initially_nothing_is_pending()
    {
        _tracker.HasPending.Should().BeFalse();
    }

    [Fact]
    public void Retire_keeps_the_client_without_a_native_call()
    {
        var gatt = new Handle();

        _tracker.Retire(gatt).Action.Should().Be(RetiredGattAction.None);

        _tracker.HasPending.Should().BeTrue();
        _tracker.IsRetired(gatt).Should().BeTrue();
    }

    [Fact]
    public void Connected_after_retire_asks_for_disconnect_then_disconnected_closes_once()
    {
        var gatt = new Handle();
        _tracker.Retire(gatt);

        var first = _tracker.OnCallback(gatt, connected: true, success: true);
        first.Should().Be(new RetiredGattStep<Handle>(RetiredGattAction.Disconnect, gatt));

        var second = _tracker.OnCallback(gatt, connected: false, success: true);
        second.Should().Be(new RetiredGattStep<Handle>(RetiredGattAction.Close, gatt));

        // nothing more after the close
        _tracker.OnCallback(gatt, connected: false, success: true).Action.Should().Be(RetiredGattAction.None);
        _tracker.OnTimeout(gatt, RetiredGattPhase.AwaitingResult).Action.Should().Be(RetiredGattAction.None);
    }

    [Fact]
    public void Repeated_connected_asks_for_disconnect_only_once()
    {
        var gatt = new Handle();
        _tracker.Retire(gatt);

        _tracker.OnCallback(gatt, connected: true, success: true).Action.Should().Be(RetiredGattAction.Disconnect);
        _tracker.OnCallback(gatt, connected: true, success: true).Action.Should().Be(RetiredGattAction.None);
    }

    [Fact]
    public void Disconnected_without_connected_closes()
    {
        var gatt = new Handle();
        _tracker.Retire(gatt);

        _tracker.OnCallback(gatt, connected: false, success: true).Should().Be(new RetiredGattStep<Handle>(RetiredGattAction.Close, gatt));
    }

    [Fact]
    public void Timeout_without_any_result_disconnects_and_closes_once()
    {
        var gatt = new Handle();
        _tracker.Retire(gatt);

        _tracker.OnTimeout(gatt, RetiredGattPhase.AwaitingResult).Should().Be(new RetiredGattStep<Handle>(RetiredGattAction.DisconnectAndClose, gatt));
        _tracker.OnTimeout(gatt, RetiredGattPhase.AwaitingResult).Action.Should().Be(RetiredGattAction.None);
    }

    [Fact]
    public void Timeout_after_connected_still_closes_even_if_disconnected_never_arrives()
    {
        var gatt = new Handle();
        _tracker.Retire(gatt);
        _tracker.OnCallback(gatt, connected: true, success: true);
        _tracker.Phase.Should().Be(RetiredGattPhase.Disconnecting);

        // the timer of the first phase is stale now and must not close the client
        _tracker.OnTimeout(gatt, RetiredGattPhase.AwaitingResult).Action.Should().Be(RetiredGattAction.None);
        _tracker.HasPending.Should().BeTrue();

        _tracker.OnTimeout(gatt, RetiredGattPhase.Disconnecting).Should().Be(new RetiredGattStep<Handle>(RetiredGattAction.Close, gatt));
        _tracker.HasPending.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_failure_status_closes_without_a_disconnect(bool connected)
    {
        var gatt = new Handle();
        _tracker.Retire(gatt);

        // e.g. status 133 after the open failed
        _tracker.OnCallback(gatt, connected, success: false).Should().Be(new RetiredGattStep<Handle>(RetiredGattAction.Close, gatt));
    }

    [Fact]
    public void Disconnected_with_a_failure_status_closes_once()
    {
        var gatt = new Handle();
        _tracker.Retire(gatt);

        _tracker.OnCallback(gatt, connected: false, success: false).Action.Should().Be(RetiredGattAction.Close);
        _tracker.OnCallback(gatt, connected: false, success: false).Action.Should().Be(RetiredGattAction.None);
    }

    [Fact]
    public void Late_callback_after_close_is_ignored()
    {
        var gatt = new Handle();
        _tracker.Retire(gatt);
        _tracker.OnTimeout(gatt, RetiredGattPhase.AwaitingResult);

        _tracker.OnCallback(gatt, connected: true, success: true).Action.Should().Be(RetiredGattAction.None);
        _tracker.IsRetired(gatt).Should().BeFalse();
    }

    [Fact]
    public void Callbacks_of_a_client_that_is_not_retired_never_act()
    {
        var retired = new Handle();
        var current = new Handle();
        _tracker.Retire(retired);

        _tracker.IsRetired(current).Should().BeFalse();
        _tracker.OnCallback(current, connected: true, success: true).Action.Should().Be(RetiredGattAction.None);
        _tracker.OnCallback(current, connected: false, success: true).Action.Should().Be(RetiredGattAction.None);
        _tracker.OnTimeout(current, RetiredGattPhase.AwaitingResult).Action.Should().Be(RetiredGattAction.None);

        _tracker.IsRetired(retired).Should().BeTrue("a foreign callback must not end the retirement");
    }

    [Fact]
    public void Second_retire_closes_the_first_client()
    {
        var first = new Handle();
        var second = new Handle();
        _tracker.Retire(first);

        var step = _tracker.Retire(second);

        step.Should().Be(new RetiredGattStep<Handle>(RetiredGattAction.Close, first));
        _tracker.IsRetired(first).Should().BeFalse();
        _tracker.IsRetired(second).Should().BeTrue();

        // the callbacks of the replaced client do nothing
        _tracker.OnCallback(first, connected: false, success: true).Action.Should().Be(RetiredGattAction.None);
    }

    [Fact]
    public void A_custom_comparer_decides_which_handles_are_the_same_client()
    {
        // two wrappers of the same Java object have different references but the same id
        var tracker = new RetiredGattTracker<Wrapper>(new IdComparer());
        tracker.Retire(new Wrapper(7));

        tracker.IsRetired(new Wrapper(7)).Should().BeTrue();
        tracker.IsRetired(new Wrapper(8)).Should().BeFalse();
        tracker.OnCallback(new Wrapper(7), connected: false, success: true).Action.Should().Be(RetiredGattAction.Close);
    }

    private sealed record Wrapper(int Id);

    private sealed class IdComparer : System.Collections.Generic.IEqualityComparer<Wrapper>
    {
        public bool Equals(Wrapper? x, Wrapper? y) => x?.Id == y?.Id;
        public int GetHashCode(Wrapper obj) => obj.Id;
    }
}
