// IConnectFailureExplainer: lets a platform say WHY one connect attempt failed (for example a full USB advertiser stick).
using System;

namespace BrickController2.McpServer.Control;

/// <summary>
/// Optional platform seam of <c>connect_device</c>. The tool watches every connect attempt through it and appends the reason to
/// the error when the platform knows one. Without an implementation the error stays generic.
/// </summary>
public interface IConnectFailureExplainer
{
    /// <summary>
    /// Starts watching the connect attempt that runs in the CURRENT async flow. It is called right before the device is asked
    /// to connect (inside the same flow), so the platform can tie what it observes to this attempt and to no other.
    /// </summary>
    /// <returns>The watch; the tool disposes it when the attempt is over.</returns>
    IConnectWatch Watch();
}

/// <summary>
/// The watch of one connect attempt.
/// </summary>
public interface IConnectWatch : IDisposable
{
    /// <summary>
    /// The reason the attempt failed, as a sentence for the error message, or null when the platform has none (the generic error
    /// is used then). Read after the connect returned and before the watch is disposed.
    /// </summary>
    string? Explain();
}
