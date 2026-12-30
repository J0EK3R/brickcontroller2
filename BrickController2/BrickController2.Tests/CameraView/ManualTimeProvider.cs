// Controllable clock for the camera view tests.
using System;

namespace BrickController2.Tests.CameraView;

/// <summary>
/// <see cref="TimeProvider"/> whose time only moves when a test advances it (1 tick = 1 ms for the timestamp).
/// </summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private long _milliseconds;

    /// <inheritdoc />
    public override long TimestampFrequency => 1000;

    /// <inheritdoc />
    public override long GetTimestamp() => _milliseconds;

    /// <summary>
    /// Moves the clock forward.
    /// </summary>
    public void Advance(TimeSpan span) => _milliseconds += (long)span.TotalMilliseconds;
}
