// Autofac registrations of the MCP outputs extension (real channel values in get_outputs).
using Autofac;
using BrickController2.McpServer.Outputs;
using BrickController2.McpServer.Protocol;
using BrickController2.McpServer.Tools;

namespace BrickController2.McpServer.DI;

/// <summary>
/// Extends <c>get_outputs</c> without touching the MCP block: the tool is wrapped by a decorator and an observer
/// keeps the core output store switched on while the server is enabled. Register it after
/// <see cref="McpServerModule"/>; it adds no BLE decorator, so the "capture decorator is last" rule stays valid.
/// </summary>
public sealed class McpOutputsModule : Module
{
    /// <inheritdoc />
    protected override void Load(ContainerBuilder builder)
    {
        // IStartable makes Autofac create the singleton (and register the observer) when the container is built.
        builder.RegisterType<PlaybackOutputObserver>().AsSelf().As<IStartable>().SingleInstance();

        // Only the get_outputs registration is decorated; decorators are applied at resolve time, so the
        // registration order relative to McpServerModule does not matter.
        builder.RegisterDecorator<PlaybackOutputsToolDecorator, IMcpTool>(ctx => ctx.ImplementationType == typeof(GetOutputsTool));
    }
}
