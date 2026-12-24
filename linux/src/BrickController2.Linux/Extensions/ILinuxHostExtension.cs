// ILinuxHostExtension: the extension point through which optional blocks (for example MCP and MQTT) join the Linux host.
using System.Collections.Generic;
using Autofac;

namespace BrickController2.Linux.Extensions;

/// <summary>
/// An optional add-on of the host. The host discovers implementations in assemblies named
/// <c>BrickController2.Linux.Ext*.dll</c> next to the executable (see <see cref="ExtensionLoader"/>); the core host has
/// no compile time dependency on any of them.
/// </summary>
public interface ILinuxHostExtension
{
    /// <summary>
    /// Short display name, shown on the status page.
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Creates the Autofac modules of the extension. The host registers them after the platform and core modules, in the
    /// order returned here.
    /// </summary>
    /// <param name="context">Host facts and the platform hooks (dispatcher, clipboard).</param>
    IEnumerable<Module> CreateModules(LinuxExtensionContext context);

    /// <summary>
    /// One line of text per integration for the status page (for example "MCP: listening on port 8765").
    /// </summary>
    /// <param name="services">The built container.</param>
    IReadOnlyList<string> StatusLines(IComponentContext services);
}
