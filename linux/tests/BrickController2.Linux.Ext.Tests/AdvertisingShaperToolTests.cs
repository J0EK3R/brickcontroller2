// Test of the MCP tool advertising_shaper in the composed Linux host (the diagnostics themselves are tested in the core tests).
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using BrickController2.McpServer.Protocol;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Ext.Tests;

public sealed class AdvertisingShaperToolTests
{
    [Fact]
    public async Task The_tool_is_registered_and_not_supported_without_the_real_bluetooth_service()
    {
        using var host = new ExtensionHost(); // simulated Bluetooth: there is no Linux advertising shaper to report
        var tool = host.Container.Resolve<IEnumerable<IMcpTool>>().Single(t => t.Name == "advertising_shaper");

        var answer = await tool.ExecuteAsync(new ToolArguments(new JsonObject()), CancellationToken.None);

        tool.IsReadOnly.Should().BeTrue();
        answer["supported"]!.GetValue<bool>().Should().BeFalse();
    }
}
