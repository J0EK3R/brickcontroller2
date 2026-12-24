// ExtensionRegistry: the loaded extensions, available to the web layer through the container.
using System.Collections.Generic;
using System.Linq;
using Autofac;

namespace BrickController2.Linux.Extensions;

/// <summary>
/// Holds the loaded extensions so the status page can ask them for their lines.
/// </summary>
public sealed class ExtensionRegistry
{
    private readonly IReadOnlyList<ILinuxHostExtension> _extensions;
    private readonly IComponentContext _services;

    /// <summary>
    /// Creates the registry.
    /// </summary>
    /// <param name="extensions">The loaded extensions.</param>
    /// <param name="services">The container the extensions run in.</param>
    public ExtensionRegistry(IReadOnlyList<ILinuxHostExtension> extensions, IComponentContext services)
    {
        _extensions = extensions;
        _services = services;
    }

    /// <summary>
    /// Names of the loaded extensions.
    /// </summary>
    public IReadOnlyList<string> Names => _extensions.Select(e => e.Name).ToList();

    /// <summary>
    /// The status lines of all extensions (a failing extension reports the error instead of breaking the page).
    /// </summary>
    public IReadOnlyList<string> StatusLines()
    {
        var lines = new List<string>();
        foreach (var extension in _extensions)
        {
            try
            {
                lines.AddRange(extension.StatusLines(_services));
            }
            catch (System.Exception ex)
            {
                lines.Add($"{extension.Name}: status unavailable ({ex.Message})");
            }
        }

        return lines;
    }
}
