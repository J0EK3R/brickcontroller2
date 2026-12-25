// Tests of the QR payload and of the access as the server service hands it out.
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Access;
using BrickController2.McpServer.Diagnostics;
using BrickController2.McpServer.Hosting;
using BrickController2.McpServer.Protocol;
using BrickController2.McpServer.Security;
using BrickController2.McpServer.Settings;
using FluentAssertions;
using Moq;
using Xunit;

namespace BrickController2.Tests.Mcp;

public class McpAccessTests
{
    private const string Token = "dummy-token";

    [Fact]
    public void Payload_IsTheClaudeMcpServersJson_WithNameUrlAndBearer()
    {
        var payload = McpAccessBuilder.BuildPayload("http://192.168.0.5:8765/mcp", Token);

        payload.Should().Be("{\"mcpServers\":{\"bc2\":{\"type\":\"http\",\"url\":\"http://192.168.0.5:8765/mcp\",\"headers\":{\"Authorization\":\"Bearer dummy-token\"}}}}");
        payload.Should().NotContain("\n").And.NotContain("\": \"").And.NotContain(", \""); // compact: keeps the code small
    }

    [Theory]
    [InlineData("quo\"te")]
    [InlineData("back\\slash")]
    [InlineData("new\nline")]
    [InlineData("uni\u00e4\u20ac\U0001F600")]
    public void Payload_EscapesTheToken_AndParsesBack(string token)
    {
        var payload = McpAccessBuilder.BuildPayload("http://10.0.0.1:1234/mcp", token);

        using var doc = JsonDocument.Parse(payload);
        var server = doc.RootElement.GetProperty("mcpServers").GetProperty("bc2");
        server.GetProperty("type").GetString().Should().Be("http");
        server.GetProperty("url").GetString().Should().Be("http://10.0.0.1:1234/mcp");
        server.GetProperty("headers").GetProperty("Authorization").GetString().Should().Be("Bearer " + token);
    }

    [Fact]
    public void Payload_IsPureAscii_EvenWithUnicodeTokens()
    {
        McpAccessBuilder.BuildPayload("http://10.0.0.1:1234/mcp", "uni\u00e4\u20ac+x").Should().MatchRegex("^[\\x20-\\x7e]*$");
    }

    [Fact]
    public void ToString_IsRedacted_ForEveryState()
    {
        var ok = McpAccess.Available("http://1.2.3.4:1/mcp", [], McpAccessBuilder.BuildPayload("http://1.2.3.4:1/mcp", Token));

        ok.ToString().Should().Be("McpAccess(redacted)").And.NotContain(Token);
        McpAccess.Unavailable(McpAccessState.ServerOff).ToString().Should().Be("McpAccess(redacted)");
        $"{ok}".Should().NotContain(Token);
    }

    /// <summary>
    /// Host service with fake settings, host and addresses.
    /// </summary>
    private sealed class Rig
    {
        public readonly McpBuffers Buffers = new();
        public readonly FixedTokenStore Tokens = new(Token);
        public List<LanCandidate> Addresses { get; } =
            [new("192.168.0.5", NetworkInterfaceType.Wireless80211, "wlan0", true), new("10.8.0.9", NetworkInterfaceType.Ethernet, "eth0", true), new("127.0.0.1", NetworkInterfaceType.Loopback, "lo", false)];
        public readonly McpServerHostService Service;

        public Rig()
        {
            var manager = new Mock<IDeviceManager>();
            manager.SetupGet(m => m.Devices).Returns(new ObservableCollection<Device>());
            var settings = new MemorySettings();
            var endpoint = new McpHttpEndpoint(
                new McpProtocolHandler(new McpToolRegistry([]), Buffers.Trace),
                new McpAuthenticator(Tokens, Buffers.Time),
                Buffers.State,
                Buffers.Trace);
            Buffers.State.CaptureEnabled = false;
            Service = new McpServerHostService(
                settings,
                Tokens,
                new NoopHost(),
                new Lazy<McpHttpEndpoint>(endpoint),
                Buffers.State,
                Buffers.Trace,
                Buffers.Ble,
                new Lazy<DeviceEventsObserver>(() => new DeviceEventsObserver(manager.Object, Buffers.Trace)),
                new UnhandledExceptionObserver(Buffers.Trace),
                new McpLogSink(Buffers.Trace),
                new DebugTraceListener(Buffers.Trace))
            {
                AddressScanner = () => new AddressScan(Addresses, "addresses: test"),
            };
        }
    }

    private sealed class MemorySettings : IMcpSettings
    {
        public bool Enabled { get; set; }
        public int Port { get; set; } = 9100;
        public int TraceCapacity { get; set; } = 2000;
    }

    private sealed class NoopHost : IMcpHttpHost
    {
        public Task StartAsync(int port, McpHttpHandler handler) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public void Dispose()
        {
        }
    }

    [Fact]
    public void GetAccess_WhileServerIsOff_IsServerOff_WithoutPayload()
    {
        var access = new Rig().Service.GetAccess();

        access.State.Should().Be(McpAccessState.ServerOff);
        access.Payload.Should().BeNull();
        access.Url.Should().BeNull();
    }

    [Fact]
    public async Task GetAccess_WhileRunning_UsesTheBestLanAddressAndTheConfiguredPort()
    {
        var rig = new Rig();
        await rig.Service.SetEnabledAsync(true);

        var access = rig.Service.GetAccess();

        access.State.Should().Be(McpAccessState.Ok);
        access.Url.Should().Be("http://192.168.0.5:9100/mcp");
        access.OtherUrls.Should().Equal("http://10.8.0.9:9100/mcp");
        access.Payload.Should().Be(McpAccessBuilder.BuildPayload("http://192.168.0.5:9100/mcp", Token));
        access.Payload.Should().NotContain("localhost").And.NotContain("127.0.0.1");
        await rig.Service.SetEnabledAsync(false);
    }

    [Fact]
    public async Task GetAccess_PicksTheAddressAtCallTime_NotAtServerStart()
    {
        var rig = new Rig();
        await rig.Service.SetEnabledAsync(true);
        rig.Addresses.Insert(0, new LanCandidate("192.168.77.7", NetworkInterfaceType.Wireless80211, "wlan1", true));

        rig.Service.GetAccess().Url.Should().Be("http://192.168.77.7:9100/mcp");
        await rig.Service.SetEnabledAsync(false);
    }

    [Fact]
    public async Task GetAccess_WithoutUsableAddress_IsNoAddress()
    {
        var rig = new Rig();
        rig.Addresses.Clear();
        rig.Addresses.Add(new LanCandidate("169.254.1.1", NetworkInterfaceType.Ethernet, "eth0", false));
        await rig.Service.SetEnabledAsync(true);

        var access = rig.Service.GetAccess();

        access.State.Should().Be(McpAccessState.NoAddress);
        access.Payload.Should().BeNull();
        await rig.Service.SetEnabledAsync(false);
    }

    [Fact]
    public async Task GetAccess_AndServerStart_WriteOneDiagnosticLine_WithoutToken()
    {
        var rig = new Rig();
        await rig.Service.SetEnabledAsync(true);
        rig.Service.GetAccess();

        var lines = rig.Buffers.Trace.Entries.ReadSince(0, 1000).Entries.Select(e => e.Item.Message).Where(m => m.StartsWith("addresses:")).ToList();

        lines.Should().HaveCount(2); // start + access request
        string.Concat(lines).Should().NotContain(Token);
        await rig.Service.SetEnabledAsync(false);
    }

    [Fact]
    public async Task RefreshAddress_UpdatesTheStatusUrl_OnlyWhenItChanged()
    {
        var rig = new Rig();
        await rig.Service.SetEnabledAsync(true);
        var raised = 0;
        rig.Service.StatusChanged += (_, _) => raised++;

        rig.Service.RefreshAddress();
        raised.Should().Be(0);

        rig.Addresses.Insert(0, new LanCandidate("192.168.77.7", NetworkInterfaceType.Wireless80211, "wlan1", true));
        rig.Service.RefreshAddress();

        raised.Should().Be(1);
        rig.Service.Status.Url.Should().Be("http://192.168.77.7:9100/mcp");
        await rig.Service.SetEnabledAsync(false);
    }

    [Fact]
    public void RefreshAddress_WhileStopped_DoesNothing()
    {
        var rig = new Rig();

        rig.Service.RefreshAddress();

        rig.Service.Status.State.Should().Be(McpServerState.Stopped);
    }

    [Fact]
    public async Task RegenerateToken_RaisesStatusChanged_SoOpenCodesClose()
    {
        var rig = new Rig();
        await rig.Service.SetEnabledAsync(true);
        var raised = 0;
        rig.Service.StatusChanged += (_, _) => raised++;

        var token = rig.Service.RegenerateToken();

        raised.Should().Be(1);
        rig.Service.GetAccess().Payload.Should().Contain(token).And.NotContain(Token);
        await rig.Service.SetEnabledAsync(false);
    }

    [Fact]
    public async Task ClaudeCommand_AndStatusUrl_UseTheSameAddressAsTheQrCode()
    {
        var rig = new Rig();
        await rig.Service.SetEnabledAsync(true);

        rig.Service.Status.Url.Should().Be(rig.Service.GetAccess().Url);
        rig.Service.BuildClaudeCommand().Should().Contain(rig.Service.GetAccess().Url);
        await rig.Service.SetEnabledAsync(false);
    }

    [Fact]
    public async Task FullFlow_LeavesNeitherTokenNorPayloadInTheTraceBuffer()
    {
        var rig = new Rig();
        await rig.Service.SetEnabledAsync(true);

        var access = rig.Service.GetAccess();
        _ = QrMatrix.Encode(access.Payload!);
        _ = access.ToString();
        rig.Service.RegenerateToken();
        await rig.Service.SetEnabledAsync(false);

        var all = rig.Buffers.Trace.Entries.ReadSince(0, 10000).Entries.Select(e => e.Item.Message + e.Item.Source);
        string.Concat(all).Should().NotContain(Token).And.NotContain("Bearer").And.NotContain("mcpServers");
    }
}
