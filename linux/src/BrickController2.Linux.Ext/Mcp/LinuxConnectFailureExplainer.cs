// LinuxConnectFailureExplainer: tells connect_device when a device did not connect because the USB stick had no free set.
using BrickController2.Linux.UsbStick;
using BrickController2.McpServer.Control;

namespace BrickController2.Linux.Ext.Mcp;

/// <summary>
/// <see cref="IConnectFailureExplainer"/> of the Linux host. Every watch is a <see cref="StickConnectAttempt"/> of the async
/// flow of the connect, so the reason (every stick set in use, with the hint what to do) belongs to exactly that attempt. The
/// wording is the one of the web pages (<see cref="StickConnectAttempt.NoFreeSetOnlyText"/> and its sibling).
/// </summary>
public sealed class LinuxConnectFailureExplainer : IConnectFailureExplainer
{
    /// <inheritdoc />
    public IConnectWatch Watch() => new StickWatch(StickConnectAttempt.Begin());

    /// <summary>
    /// The watch of one attempt; disposing it ends the attempt of the flow.
    /// </summary>
    private sealed class StickWatch(StickConnectAttempt attempt) : IConnectWatch
    {
        /// <inheritdoc />
        public string? Explain() => attempt.Reason;

        /// <inheritdoc />
        public void Dispose() => attempt.Dispose();
    }
}
