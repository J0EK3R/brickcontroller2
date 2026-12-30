// Shared runtime state of the MCP server: capture switch, counters and start time.
using System;
using System.Collections.Concurrent;
using System.Threading;

namespace BrickController2.McpServer.Diagnostics;

/// <summary>
/// Singleton state shared by the HTTP layer, the capture code and the tools.
/// Capturing is only active while the server is enabled, so a disabled server costs one volatile read per BLE call.
/// </summary>
public sealed class McpRuntimeState
{
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, byte> _clients = new();
    private long _requestCount;
    private volatile bool _captureEnabled;
    private long _startedTicks;

    /// <summary>
    /// Creates the state.
    /// </summary>
    /// <param name="time">Clock used for uptimes.</param>
    public McpRuntimeState(TimeProvider time)
    {
        _time = time;
        _startedTicks = time.GetTimestamp();
    }

    /// <summary>
    /// Whether trace and BLE traffic are captured (true while the server runs).
    /// </summary>
    public bool CaptureEnabled
    {
        get => _captureEnabled;
        set => _captureEnabled = value;
    }

    /// <summary>
    /// Number of authorized MCP requests since the server was started.
    /// </summary>
    public long RequestCount => Interlocked.Read(ref _requestCount);

    /// <summary>
    /// Number of distinct client addresses seen since the server was started.
    /// </summary>
    public int ClientsSeen => _clients.Count;

    /// <summary>
    /// Seconds since the server was started (or the state was reset).
    /// </summary>
    public double UptimeSeconds => _time.GetElapsedTime(Interlocked.Read(ref _startedTicks)).TotalSeconds;

    /// <summary>
    /// Counts one authorized request of the given client.
    /// </summary>
    /// <param name="clientAddress">Remote address of the client.</param>
    public void RegisterRequest(string clientAddress)
    {
        Interlocked.Increment(ref _requestCount);
        _clients.TryAdd(clientAddress, 0);
    }

    /// <summary>
    /// Resets counters and the uptime (called when the server is started).
    /// </summary>
    public void Reset()
    {
        Interlocked.Exchange(ref _requestCount, 0);
        Interlocked.Exchange(ref _startedTicks, _time.GetTimestamp());
        _clients.Clear();
    }
}
