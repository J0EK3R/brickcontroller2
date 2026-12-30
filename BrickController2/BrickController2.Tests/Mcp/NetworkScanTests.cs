// Tests of reading the network interfaces defensively (Android quirks): failing interfaces, status Unknown, route fallback.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using BrickController2.McpServer.Hosting;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.Mcp;

public class NetworkScanTests
{
    private static NicProbe Nic(string name, string address, OperationalStatus status = OperationalStatus.Up, NetworkInterfaceType type = NetworkInterfaceType.Wireless80211, bool gateway = true) =>
        new(name, type, status, () => [address], () => gateway);

    private static AddressScan Scan(IReadOnlyList<NicProbe> nics, string? route = null) =>
        NetworkAddressProvider.Scan(() => nics, () => route);

    [Fact]
    public void OneThrowingInterface_DoesNotLoseTheOthers()
    {
        var broken = new NicProbe("epdg0", NetworkInterfaceType.Unknown, OperationalStatus.Up, () => throw new InvalidOperationException("denied"), () => false);

        var scan = Scan([broken, Nic("wlan0", "192.168.0.23")]);

        scan.Candidates.Select(c => c.Address).Should().Equal("192.168.0.23");
        scan.Diagnostics.Should().Contain("epdg0").And.Contain("err=InvalidOperationException").And.Contain("wlan0 type=Wireless80211 status=Up ipv4=1 gw=yes err=-");
    }

    [Fact]
    public void FailingGatewayQuery_KeepsTheAddress()
    {
        var nic = new NicProbe("wlan0", NetworkInterfaceType.Wireless80211, OperationalStatus.Up, () => ["192.168.0.23"], () => throw new UnauthorizedAccessException());

        var scan = Scan([nic]);

        scan.Candidates.Should().ContainSingle(c => c.Address == "192.168.0.23" && !c.HasGateway);
        scan.Diagnostics.Should().Contain("gw=? err=UnauthorizedAccessException");
    }

    [Fact]
    public void StatusUnknown_IsAccepted_ButRankedAfterUp()
    {
        var scan = Scan([Nic("wlan0", "192.168.0.23", OperationalStatus.Unknown), Nic("eth0", "10.0.0.5", OperationalStatus.Up, NetworkInterfaceType.Ethernet)]);

        scan.Candidates.Should().HaveCount(2);
        NetworkAddressProvider.PickBest(scan.Candidates).Select(c => c.Address).Should().Equal("10.0.0.5", "192.168.0.23");
    }

    [Theory]
    [InlineData(OperationalStatus.Down)]
    [InlineData(OperationalStatus.Dormant)]
    [InlineData(OperationalStatus.NotPresent)]
    public void InactiveInterfaces_AreNotCandidates(OperationalStatus status)
    {
        Scan([Nic("wlan0", "192.168.0.23", status)]).Candidates.Should().BeEmpty();
    }

    [Fact]
    public void FailingEnumeration_IsReported_AndTriesTheFallback()
    {
        var scan = NetworkAddressProvider.Scan(() => throw new PlatformNotSupportedException(), () => "192.168.0.23");

        scan.Diagnostics.Should().Contain("enumeration failed (PlatformNotSupportedException)").And.Contain("fallback=used(192.168.0.23)");
        NetworkAddressProvider.PickBest(scan.Candidates).Select(c => c.Address).Should().Equal("192.168.0.23");
    }

    [Fact]
    public void Fallback_IsNotUsed_WhenAUsableInterfaceExists()
    {
        var scan = Scan([Nic("wlan0", "192.168.0.23")], route: "10.9.9.9");

        scan.Candidates.Select(c => c.Address).Should().Equal("192.168.0.23");
        scan.Diagnostics.Should().Contain("fallback=not needed");
    }

    [Fact]
    public void Fallback_IsUsed_WhenOnlyUnusableInterfacesExist()
    {
        var scan = Scan([Nic("rmnet0", "10.20.30.40"), Nic("wlan0", "169.254.3.4")], route: "192.168.0.23");

        NetworkAddressProvider.PickBest(scan.Candidates).Select(c => c.Address).Should().Equal("192.168.0.23");
        scan.Diagnostics.Should().Contain("fallback=used(192.168.0.23)");
    }

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("169.254.1.1")]
    [InlineData("127.0.0.1")]
    [InlineData("not-an-address")]
    public void Fallback_IsRejected_WhenNotPrivateOrNotUsable(string route)
    {
        var scan = Scan([], route);

        NetworkAddressProvider.PickBest(scan.Candidates).Should().BeEmpty();
        scan.Diagnostics.Should().Contain($"fallback=rejected({route})");
    }

    [Fact]
    public void Fallback_NoneOrFailing_IsReported()
    {
        Scan([], route: null).Diagnostics.Should().Contain("fallback=none");
        NetworkAddressProvider.Scan(() => [], () => throw new System.Net.Sockets.SocketException()).Diagnostics.Should().Contain("fallback=failed(SocketException)");
    }

    [Fact]
    public void RealScan_NeverThrows_AndHasADiagnosticLine()
    {
        var scan = NetworkAddressProvider.Scan();

        scan.Diagnostics.Should().StartWith("addresses: ").And.Contain("fallback=");
    }
}
