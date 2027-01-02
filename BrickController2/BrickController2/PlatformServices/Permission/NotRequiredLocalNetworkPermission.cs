using Microsoft.Maui.ApplicationModel;
using System.Threading.Tasks;

namespace BrickController2.PlatformServices.Permission;

/// <summary>
/// Local network permission for platforms that have no such permission: it is always granted.
/// </summary>
public class NotRequiredLocalNetworkPermission : ILocalNetworkPermission
{
    /// <inheritdoc />
    public Task<PermissionStatus> CheckStatusAsync() => Task.FromResult(PermissionStatus.Granted);

    /// <inheritdoc />
    public Task<PermissionStatus> RequestAsync() => Task.FromResult(PermissionStatus.Granted);
}
