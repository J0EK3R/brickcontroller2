// Short connection test of a camera address for the camera list page.
using System;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CameraView.Streaming;

namespace BrickController2.CameraView.Settings;

/// <summary>
/// Outcome of a camera test.
/// </summary>
/// <param name="Frames">Number of pictures received during the test.</param>
/// <param name="Error">Kind of the last failure (never the address), empty when none happened.</param>
public sealed record CameraTestResult(long Frames, string Error)
{
    /// <summary>
    /// True when at least one picture arrived.
    /// </summary>
    public bool Success => Frames > 0;
}

/// <summary>
/// Opens the stream of an address for a few seconds and counts the pictures; nothing is decoded or shown.
/// </summary>
public sealed class CameraConnectionTester
{
    /// <summary>
    /// How long a test listens.
    /// </summary>
    public static readonly TimeSpan DefaultDuration = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Runs the test for <paramref name="duration"/> (or until cancelled) and reports what arrived.
    /// </summary>
    public async Task<CameraTestResult> TestAsync(Uri uri, TimeSpan duration, CancellationToken token)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(duration);
        var time = TimeProvider.System;
        var session = new MjpegStreamSession(uri, new LatestFrameSlot(), new StreamHealth(time), new ReconnectPolicy(), new MjpegSessionOptions(), time);
        await session.RunAsync(cts.Token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return new CameraTestResult(session.FramesReceived, session.LastError);
    }
}
