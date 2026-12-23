// Serialises scan_devices, rename_device and delete_device and remembers a running MCP scan.
using System.Threading;

namespace BrickController2.McpServer.Control;

/// <summary>
/// One instance for the three device management tools: rename and delete run one at a time, and both are refused while
/// a scan runs (a scan of the app page is detected through <c>IDeviceManager.IsScanning</c>, an MCP scan through this flag).
/// </summary>
public sealed class DeviceManagementGate
{
    private int _scanning;

    /// <summary>
    /// Serialises rename and delete.
    /// </summary>
    public SemaphoreSlim Serial { get; } = new(1, 1);

    /// <summary>
    /// Whether an MCP scan is running.
    /// </summary>
    public bool IsScanning => Volatile.Read(ref _scanning) == 1;

    /// <summary>
    /// Marks a scan as running.
    /// </summary>
    /// <returns>False when an MCP scan already runs.</returns>
    public bool TryBeginScan() => Interlocked.CompareExchange(ref _scanning, 1, 0) == 0;

    /// <summary>
    /// Marks the scan as finished.
    /// </summary>
    public void EndScan() => Volatile.Write(ref _scanning, 0);
}
