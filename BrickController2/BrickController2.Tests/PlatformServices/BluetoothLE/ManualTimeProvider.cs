using System;

namespace BrickController2.Tests.PlatformServices.BluetoothLE;

/// <summary>
/// Time source for the shaper tests: time only moves when the test calls <see cref="Advance"/>,
/// so the scheduler tests need no real sleeps.
/// </summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private long _timestamp = 1_000_000;

    /// <summary>
    /// Ticks per second of the timestamps (same as <see cref="TimeSpan"/>)
    /// </summary>
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <summary>
    /// Returns the current manual time.
    /// </summary>
    public override long GetTimestamp() => _timestamp;

    /// <summary>
    /// Moves the time forward.
    /// </summary>
    public void Advance(TimeSpan span) => _timestamp += span.Ticks;

    /// <summary>
    /// Moves the time forward by a number of milliseconds.
    /// </summary>
    public void AdvanceMs(int milliseconds) => Advance(TimeSpan.FromMilliseconds(milliseconds));
}
