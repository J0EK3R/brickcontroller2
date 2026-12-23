// Shared "is this device quiet enough to be changed" check of set_device_settings, rename_device and delete_device.
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;

namespace BrickController2.McpServer.Control;

/// <summary>
/// Applies the state rules for tools that change stored data of a device: no connect/disconnect in flight, the app does not
/// use the device, no running motion, no calibration, and (optionally) no MCP connection either.
/// </summary>
public sealed class DeviceStateGuard
{
    private readonly ControlSession _session;
    private readonly OutputLeaseManager _leases;
    private readonly RawSender _raw;
    private readonly CalibrationGuard _calibration;

    /// <summary>
    /// Creates the guard.
    /// </summary>
    /// <param name="session">Control session (ownership, pending connects, devices in use).</param>
    /// <param name="leases">Output leases and raw holds.</param>
    /// <param name="raw">Raw sender.</param>
    /// <param name="calibration">Calibration bookkeeping.</param>
    public DeviceStateGuard(ControlSession session, OutputLeaseManager leases, RawSender raw, CalibrationGuard calibration)
    {
        _session = session;
        _leases = leases;
        _raw = raw;
        _calibration = calibration;
    }

    /// <summary>
    /// Throws the tool error with a stable code when the device must not be changed now.
    /// </summary>
    /// <param name="device">The device.</param>
    /// <param name="allowMcpConnected">True when a connection owned by MCP is fine (settings apply live); false refuses every connected device.</param>
    /// <param name="token">Cancellation of the request.</param>
    public async Task CheckAsync(Device device, bool allowMcpConnected, CancellationToken token)
    {
        var state = device.DeviceState;
        if (state is not (DeviceState.Connected or DeviceState.Disconnected))
        {
            throw ControlErrors.Make(ControlErrors.DeviceBusy, $"Device '{device.Id}' is {state}; try again in a moment.");
        }

        if (state == DeviceState.Connected)
        {
            if (_session.GetOwned(device) is null)
            {
                throw ControlErrors.Make(ControlErrors.DeviceInUse, $"Device '{device.Id}' is connected by the app, not by MCP; it is left alone.");
            }

            if (!allowMcpConnected)
            {
                throw ControlErrors.Make(ControlErrors.DeviceInUse, $"Device '{device.Id}' is connected by MCP; use disconnect_device first.");
            }
        }

        if (_calibration.IsCalibrating(device.Id) || _session.HasPendingConnect(device))
        {
            throw ControlErrors.Make(ControlErrors.DeviceBusy, $"Device '{device.Id}' is being calibrated or connected; try again in a moment.");
        }

        if (_leases.GetLeases(device.Id).Count > 0 || _leases.GetRawHold(device.Id) is not null || _raw.IsBusy(device))
        {
            throw ControlErrors.Make(ControlErrors.DeviceBusy, $"Device '{device.Id}' is being driven (set_output lease or raw hold); set_output 0 or stop_all first.");
        }

        var inUse = await _session.DevicesInUseAsync(token);
        if (inUse.Contains(device.Id))
        {
            throw ControlErrors.Make(ControlErrors.DeviceInUse, $"Device '{device.Id}' is open on a page or used by a creation in the app.");
        }
    }
}
