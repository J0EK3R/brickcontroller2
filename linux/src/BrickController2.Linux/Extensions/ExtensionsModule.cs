// ExtensionsModule: registers the extension infrastructure and the modules the extensions contribute.
using System.Collections.Generic;
using System.Linq;
using Autofac;

namespace BrickController2.Linux.Extensions;

/// <summary>
/// Registers <see cref="ExtensionRegistry"/>, <see cref="ClipboardRelay"/> and then the modules of every extension
/// (in extension order, then in the order the extension returned them).
/// </summary>
public sealed class ExtensionsModule : Module
{
    private readonly IReadOnlyList<ILinuxHostExtension> _extensions;
    private readonly ClipboardRelay _clipboard;
    private readonly LinuxExtensionContext _context;

    /// <summary>
    /// Creates the module.
    /// </summary>
    /// <param name="extensions">The loaded extensions.</param>
    /// <param name="context">The context handed to the extensions.</param>
    /// <param name="clipboard">The relay the context copies through.</param>
    public ExtensionsModule(IReadOnlyList<ILinuxHostExtension> extensions, LinuxExtensionContext context, ClipboardRelay clipboard)
    {
        _extensions = extensions;
        _context = context;
        _clipboard = clipboard;
    }

    /// <inheritdoc />
    protected override void Load(ContainerBuilder builder)
    {
        builder.RegisterInstance(_clipboard);
        builder.Register(c => new ExtensionRegistry(_extensions, c.Resolve<ILifetimeScope>())).AsSelf().SingleInstance();

        // modules are registered here so the order is: platform, core, web services (earlier extras), then extensions
        foreach (var module in _extensions.SelectMany(e => e.CreateModules(_context)))
        {
            builder.RegisterModule(module);
        }
    }
}
