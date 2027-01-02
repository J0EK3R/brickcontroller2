using Android.OS;
using BrickController2.PlatformServices.Permission;
using static Microsoft.Maui.ApplicationModel.Permissions;

namespace BrickController2.Droid.PlatformServices.Permission;

/// <summary>
/// Runtime permission ACCESS_LOCAL_NETWORK of Android 17 (API 37, group NEARBY_DEVICES, the same group as the
/// Bluetooth permissions, so there is no second dialog if one of them is already granted).
/// Without it Android 17 lets every TCP connection to/from the local network time out
/// (outgoing and incoming: MCP server, MQTT client, camera view).
/// </summary>
public class LocalNetworkPermission : BasePlatformPermission, ILocalNetworkPermission
{
    /// <summary>
    /// The permission is not part of the generated Android bindings of every SDK version, so the name is spelled out.
    /// </summary>
    internal const string AccessLocalNetwork = "android.permission.ACCESS_LOCAL_NETWORK";

    /// <summary>
    /// First Android API level that knows and enforces the permission (Android 17).
    /// </summary>
    internal const int FirstApiLevel = 37;

    /// <summary>
    /// The permission is only required from API 37 on; older systems get an empty list, which MAUI reports as granted.
    /// </summary>
    public override (string androidPermission, bool isRuntime)[] RequiredPermissions =>
        (int)Build.VERSION.SdkInt >= FirstApiLevel
            ? new (string androidPermission, bool isRuntime)[] { (AccessLocalNetwork, true) }
            : [];
}
