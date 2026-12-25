// Finds the IPv4 addresses of this device on the local network and ranks them by how likely another device reaches them.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace BrickController2.McpServer.Hosting;

/// <summary>
/// One IPv4 address of this device with the facts needed to rank it.
/// </summary>
/// <param name="Address">Dotted IPv4 address.</param>
/// <param name="Type">Type of the network interface (Wi-Fi, Ethernet, tunnel ...).</param>
/// <param name="Name">Name of the network interface.</param>
/// <param name="HasGateway">Whether the interface has a default gateway (i.e. is the way to the real network).</param>
public sealed record LanCandidate(string Address, NetworkInterfaceType Type, string Name, bool HasGateway);

/// <summary>
/// Provides the addresses a client on the LAN can use to reach the server.
/// </summary>
public static class NetworkAddressProvider
{
    // Virtual, tunnel and mobile data interfaces (Android: rmnet*, ccmni*, pdp*; often reported with an unknown type): their addresses
    // are normally not reachable from a phone on the home network.
    private static readonly string[] VirtualInterfacePrefixes =
        ["docker", "veth", "virbr", "br-", "vmnet", "vethernet", "tun", "tap", "tailscale", "zt", "utun", "rmnet", "ccmni", "pdp", "wwan"];

    /// <summary>
    /// Returns the ranked IPv4 addresses of all active, non-loopback network interfaces (best first).
    /// </summary>
    public static IReadOnlyList<string> GetLanAddresses() => PickBest(GetCandidates()).Select(c => c.Address).ToList();

    /// <summary>
    /// Reads the IPv4 addresses of the active, non-loopback network interfaces.
    /// </summary>
    public static IReadOnlyList<LanCandidate> GetCandidates()
    {
        try
        {
            var result = new List<LanCandidate>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback))
            {
                var properties = nic.GetIPProperties();
                var hasGateway = properties.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                result.AddRange(properties.UnicastAddresses
                    .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(a => new LanCandidate(a.Address.ToString(), nic.NetworkInterfaceType, nic.Name, hasGateway)));
            }

            return result;
        }
        catch (Exception)
        {
            // Some platforms deny the query; callers then fall back to "localhost" or report that there is no address.
            return [];
        }
    }

    /// <summary>
    /// Drops addresses nobody else can use (loopback, link-local 169.254/16, virtual, tunnel and mobile data interfaces, duplicates)
    /// and orders the rest: Wi-Fi/Ethernet first (Android often reports no gateway for Wi-Fi), then default gateway, then private
    /// ranges, then the original order.
    /// </summary>
    /// <param name="candidates">The addresses of this device.</param>
    /// <returns>The usable addresses, best first; empty if there is none.</returns>
    public static IReadOnlyList<LanCandidate> PickBest(IEnumerable<LanCandidate> candidates) =>
        candidates
            .Where(IsUsable)
            .DistinctBy(c => c.Address)
            .Select((c, index) => (Candidate: c, Index: index))
            .OrderByDescending(x => x.Candidate.Type is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet)
            .ThenByDescending(x => x.Candidate.HasGateway)
            .ThenByDescending(x => IsPrivate(x.Candidate.Address))
            .ThenBy(x => x.Index)
            .Select(x => x.Candidate)
            .ToList();

    private static bool IsUsable(LanCandidate candidate)
    {
        if (!IPAddress.TryParse(candidate.Address, out var address) || address.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        var bytes = address.GetAddressBytes();
        if (bytes[0] == 127 || bytes[0] == 0 || (bytes[0] == 169 && bytes[1] == 254))
        {
            return false; // loopback, "this host", link-local
        }

        return !VirtualInterfacePrefixes.Any(p => candidate.Name.StartsWith(p, StringComparison.OrdinalIgnoreCase))
            && candidate.Type is not (NetworkInterfaceType.Tunnel or NetworkInterfaceType.Loopback or NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2);
    }

    private static bool IsPrivate(string text)
    {
        var b = IPAddress.Parse(text).GetAddressBytes();
        return b[0] == 10 || (b[0] == 192 && b[1] == 168) || (b[0] == 172 && b[1] is >= 16 and <= 31);
    }
}
