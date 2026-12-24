// ExtensionLoader: finds the optional host extensions next to the executable.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;

namespace BrickController2.Linux.Extensions;

/// <summary>
/// Discovers <see cref="ILinuxHostExtension"/> implementations in <c>BrickController2.Linux.Ext*.dll</c> files.
/// The default load context is used on purpose, so the core and host types are shared (no type identity problems).
/// </summary>
public static class ExtensionLoader
{
    /// <summary>
    /// File name pattern of extension assemblies.
    /// </summary>
    public const string AssemblyPattern = "BrickController2.Linux.Ext*.dll";

    /// <summary>
    /// Loads and instantiates all extensions found in the folder.
    /// </summary>
    /// <param name="directory">Folder to scan (normally the application base directory).</param>
    /// <returns>The extensions, ordered by assembly file name (stable module order).</returns>
    public static IReadOnlyList<ILinuxHostExtension> Load(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return [];
        }

        return Directory.GetFiles(directory, AssemblyPattern)
            .Where(f => !f.EndsWith(".Tests.dll", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f, StringComparer.Ordinal)
            .SelectMany(LoadAssembly)
            .ToList();
    }

    /// <summary>
    /// Creates one instance of every public extension type of an assembly.
    /// </summary>
    private static IEnumerable<ILinuxHostExtension> LoadAssembly(string path)
    {
        // LoadFromAssemblyPath returns the already loaded assembly when the host references it directly
        var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(path));
        return assembly.GetExportedTypes()
            .Where(t => t is { IsAbstract: false, IsInterface: false } && typeof(ILinuxHostExtension).IsAssignableFrom(t))
            .Select(t => (ILinuxHostExtension)(Activator.CreateInstance(t) ?? throw new InvalidOperationException($"Cannot create {t}.")));
    }
}
