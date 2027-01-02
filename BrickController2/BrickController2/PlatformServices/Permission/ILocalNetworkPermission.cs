using Microsoft.Maui.ApplicationModel;
using System.Threading.Tasks;

namespace BrickController2.PlatformServices.Permission;

/// <summary>
/// The permission to talk to other devices of the local network (MCP server, MQTT broker, cameras).
/// Only Android 17 and newer (for apps targeting API 37) asks the user for it, everywhere else it is granted.
/// It is deliberately separate from <see cref="IBluetoothPermission"/>: a refusal must never hide Bluetooth devices.
/// </summary>
public interface ILocalNetworkPermission
{
    /// <summary>
    /// Gets the current state of the permission without asking the user.
    /// </summary>
    Task<PermissionStatus> CheckStatusAsync();

    /// <summary>
    /// Asks the user for the permission (no dialog if it is granted or not needed).
    /// </summary>
    Task<PermissionStatus> RequestAsync();
}
