// Autofac module that adds the read-only MCP tool advertising_shaper to the tool list.
using Autofac;
using BrickController2.McpServer.Control.Tools;
using BrickController2.McpServer.Protocol;

namespace BrickController2.McpServer.DI;

/// <summary>
/// Registers <see cref="AdvertisingShaperTool"/>. It is a module of its own so that the tool lives in the block that
/// owns the shaper diagnostics and no file of the MCP control module has to change. A host that has an advertising
/// shaper registers it as <c>IAdvertisingShaperDiagnostics</c> as well; without that registration the tool answers
/// <c>supported=false</c>.
/// </summary>
public sealed class AdvertisingShaperToolModule : Module
{
    /// <inheritdoc />
    protected override void Load(ContainerBuilder builder)
    {
        // single instance like every other tool; the diagnostics dependency is optional (constructor default null)
        builder.RegisterType<AdvertisingShaperTool>().As<IMcpTool>().SingleInstance();
    }
}
