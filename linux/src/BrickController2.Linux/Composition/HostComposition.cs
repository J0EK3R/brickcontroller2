// HostComposition: builds the Autofac registrations of the Linux host from the unchanged core modules.
using Autofac;
using Autofac.Extensions.DependencyInjection;
using BrickController2.BusinessLogic.DI;
using BrickController2.Database.DI;
using BrickController2.DeviceManagement.DI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Collections.Generic;

namespace BrickController2.Linux.Composition;

/// <summary>
/// Composition root helper. The web host calls <see cref="Configure"/> from <c>ConfigureContainer</c>; tests and
/// tools call <see cref="Build"/>. Extra modules (for example a later MCP or MQTT block) are registered last.
/// </summary>
public static class HostComposition
{
    /// <summary>
    /// Adds all registrations to an existing container builder (logging comes from the host).
    /// </summary>
    /// <param name="builder">Builder to fill.</param>
    /// <param name="options">Host options.</param>
    /// <param name="bluetoothRegistration">Registers the real Bluetooth service when not simulating.</param>
    /// <param name="extra">Additional modules, registered after the core ones.</param>
    public static void Configure(
        ContainerBuilder builder,
        LinuxHostOptions options,
        System.Action<ContainerBuilder>? bluetoothRegistration = null,
        IEnumerable<Module>? extra = null)
    {
        builder.RegisterModule(new LinuxPlatformModule(options, bluetoothRegistration));
        builder.RegisterModule(new BusinessLogicModule());
        builder.RegisterModule(new DatabaseModule());
        builder.RegisterModule(new DeviceManagementModule());
        builder.RegisterModule(new CoreSubsetModule());

        foreach (var module in extra ?? [])
        {
            builder.RegisterModule(module);
        }
    }

    /// <summary>
    /// Builds a complete container including a default logging setup (used by tests and tools).
    /// </summary>
    /// <param name="options">Host options.</param>
    /// <param name="bluetoothRegistration">Registers the real Bluetooth service when not simulating.</param>
    /// <param name="extra">Additional modules.</param>
    /// <param name="configureMore">Optional hook to override registrations (for example with fakes).</param>
    public static IContainer Build(
        LinuxHostOptions options,
        System.Action<ContainerBuilder>? bluetoothRegistration = null,
        IEnumerable<Module>? extra = null,
        System.Action<ContainerBuilder>? configureMore = null)
    {
        var builder = new ContainerBuilder();

        // logging as the web host would provide it: ILogger<T> and ILoggerFactory
        var services = new ServiceCollection();
        services.AddLogging();
        builder.Populate(services);

        Configure(builder, options, bluetoothRegistration, extra);
        configureMore?.Invoke(builder);
        return builder.Build();
    }
}
