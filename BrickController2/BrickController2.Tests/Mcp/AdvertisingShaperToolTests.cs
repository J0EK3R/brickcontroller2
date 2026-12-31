// Tests of the MCP tool advertising_shaper (read-only state, not supported without a shaper).
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using BrickController2.McpServer.Control.Tools;
using BrickController2.PlatformServices.BluetoothLE;
using FluentAssertions;
using Moq;
using Xunit;

namespace BrickController2.Tests.Mcp;

/// <summary>
/// The tool on a mocked shaper: nothing of the scheduling is tested here, only the tool contract.
/// </summary>
public class AdvertisingShaperToolTests
{
    private static AdvertisingShaperTool Create(AdvertisingShaperStatus? status)
    {
        if (status is null)
        {
            return new AdvertisingShaperTool();
        }

        var shaper = new Mock<IAdvertisingShaperDiagnostics>();
        shaper.Setup(s => s.GetStatus()).Returns(status);
        return new AdvertisingShaperTool(shaper.Object);
    }

    [Fact]
    public void Tool_IsReadOnlyAndHasNoArguments()
    {
        var tool = Create(null);

        tool.Name.Should().Be("advertising_shaper");
        tool.IsReadOnly.Should().BeTrue();
    }

    [Fact]
    public async Task Read_ReportsTheStatusOfTheShaper()
    {
        var json = await ControlHarness.Run(Create(new AdvertisingShaperStatus(3, 1, 1, 2, true, false, 8, 40)));

        json["supported"]!.GetValue<bool>().Should().BeTrue();
        json["streams"]!.GetValue<int>().Should().Be(3);
        json["nonConnectableSets"]!.GetValue<int>().Should().Be(1);
        json["connectableSets"]!.GetValue<int>().Should().Be(1);
        json["setLimit"]!.GetValue<int>().Should().Be(2);
        json["mode"]!.GetValue<string>().Should().Be("multiplexing");
        json["overloaded"]!.GetValue<bool>().Should().BeFalse();
        json["maxSets"]!.GetValue<int>().Should().Be(8);
        json["dwellMs"]!.GetValue<int>().Should().Be(40);
    }

    [Theory]
    [InlineData(0, false, "idle")]
    [InlineData(2, false, "dedicated")]
    [InlineData(2, true, "multiplexing")]
    public async Task Read_NamesTheMode(int streams, bool multiplexing, string mode)
    {
        var json = await ControlHarness.Run(Create(new AdvertisingShaperStatus(streams, 1, 0, null, multiplexing, false, 8, 40)));

        json["mode"]!.GetValue<string>().Should().Be(mode);
        json["setLimit"].Should().BeNull();
    }

    [Fact]
    public async Task WithoutAShaper_AnswersNotSupported()
    {
        var json = await ControlHarness.Run(Create(null));

        json["supported"]!.GetValue<bool>().Should().BeFalse();
        json["message"]!.GetValue<string>().Should().Contain("no advertising shaper");
    }

    [Fact]
    public void Module_RegistersTheToolWithAndWithoutDiagnostics()
    {
        // without diagnostics: the optional constructor parameter stays null, the tool answers supported=false
        var plain = new ContainerBuilder();
        plain.RegisterModule<McpServer.DI.AdvertisingShaperToolModule>();
        using var plainContainer = plain.Build();
        plainContainer.Resolve<System.Collections.Generic.IEnumerable<McpServer.Protocol.IMcpTool>>()
            .Should().ContainSingle(t => t.Name == "advertising_shaper");

        // with diagnostics registered by the platform the same tool gets them injected
        var shaper = new Mock<IAdvertisingShaperDiagnostics>();
        shaper.Setup(s => s.GetStatus()).Returns(new AdvertisingShaperStatus(1, 1, 0, null, false, false, 8, 40));
        var withShaper = new ContainerBuilder();
        withShaper.RegisterModule<McpServer.DI.AdvertisingShaperToolModule>();
        withShaper.RegisterInstance(shaper.Object).As<IAdvertisingShaperDiagnostics>();
        using var container = withShaper.Build();
        var json = ControlHarness.Run(container.Resolve<System.Collections.Generic.IEnumerable<McpServer.Protocol.IMcpTool>>()
            .Single(t => t.Name == "advertising_shaper")).GetAwaiter().GetResult();
        json["supported"]!.GetValue<bool>().Should().BeTrue();
        json["streams"]!.GetValue<int>().Should().Be(1);
    }
}
