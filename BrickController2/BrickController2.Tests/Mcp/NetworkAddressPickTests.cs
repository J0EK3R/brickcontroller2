// Tests of the ranking of the addresses of this device (which one goes into the QR code).
using System.Linq;
using System.Net.NetworkInformation;
using BrickController2.McpServer.Hosting;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.Mcp;

public class NetworkAddressPickTests
{
    private static LanCandidate Wifi(string address, bool gateway = true, string name = "wlan0") =>
        new(address, NetworkInterfaceType.Wireless80211, name, gateway);

    [Fact]
    public void EmptyList_GivesEmptyList()
    {
        NetworkAddressProvider.PickBest([]).Should().BeEmpty();
    }

    [Theory]
    [InlineData("127.0.0.1", "lo")]
    [InlineData("169.254.12.3", "wlan0")]
    [InlineData("172.17.0.1", "docker0")]
    [InlineData("10.0.0.2", "veth1234")]
    [InlineData("192.168.122.1", "virbr0")]
    [InlineData("172.18.0.1", "br-abcdef")]
    [InlineData("100.64.1.1", "tailscale0")]
    [InlineData("10.1.1.1", "vEthernet (WSL)")]
    public void UnusableAddresses_AreDropped(string address, string name)
    {
        NetworkAddressProvider.PickBest([new LanCandidate(address, NetworkInterfaceType.Ethernet, name, true)]).Should().BeEmpty();
    }

    [Theory]
    [InlineData("rmnet_data0")]
    [InlineData("ccmni1")]
    [InlineData("pdp_ip0")]
    public void MobileDataInterfaces_AreDropped_EvenWithUnknownType(string name)
    {
        NetworkAddressProvider.PickBest([new LanCandidate("10.20.30.40", NetworkInterfaceType.Unknown, name, true)]).Should().BeEmpty();
    }

    [Theory]
    [InlineData(NetworkInterfaceType.Wwanpp)]
    [InlineData(NetworkInterfaceType.Wwanpp2)]
    public void CellularTypes_AreDropped(NetworkInterfaceType type)
    {
        NetworkAddressProvider.PickBest([new LanCandidate("10.20.30.40", type, "net0", true)]).Should().BeEmpty();
    }

    [Fact]
    public void WifiWithoutGateway_BeatsAnUnknownTypeWithGateway()
    {
        var picked = NetworkAddressProvider.PickBest(
        [
            new LanCandidate("10.1.1.1", NetworkInterfaceType.Unknown, "net1", true),
            Wifi("192.168.1.20", gateway: false),
        ]);

        picked.Select(c => c.Address).Should().Equal("192.168.1.20", "10.1.1.1"); // Android: the gateway query throws, so the gateway is unknown
    }

    [Fact]
    public void TunnelInterface_IsDropped()
    {
        NetworkAddressProvider.PickBest([new LanCandidate("10.8.0.2", NetworkInterfaceType.Tunnel, "vpn", true)]).Should().BeEmpty();
    }

    [Fact]
    public void InterfaceWithGateway_WinsOverOneWithout()
    {
        var picked = NetworkAddressProvider.PickBest([Wifi("192.168.5.5", gateway: false, name: "eth1"), Wifi("10.0.0.7")]);

        picked.Select(c => c.Address).Should().Equal("10.0.0.7", "192.168.5.5");
    }

    [Fact]
    public void PrivateRange_BeatsPublic_WhenGatewayIsEqual()
    {
        var picked = NetworkAddressProvider.PickBest([Wifi("85.1.2.3"), Wifi("172.20.1.1"), Wifi("172.40.1.1")]);

        picked.Select(c => c.Address).Should().Equal("172.20.1.1", "85.1.2.3", "172.40.1.1");
    }

    [Fact]
    public void WifiOrEthernet_BeatsOtherTypes_ThenOriginalOrder()
    {
        var other = new LanCandidate("192.168.9.9", NetworkInterfaceType.Ppp, "ppp0", true);
        var picked = NetworkAddressProvider.PickBest([other, Wifi("192.168.1.2"), Wifi("192.168.1.3"), Wifi("192.168.1.2")]);

        picked.Select(c => c.Address).Should().Equal("192.168.1.2", "192.168.1.3", "192.168.9.9"); // duplicate dropped
    }
}
