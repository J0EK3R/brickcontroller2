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
/// <param name="IsUp">True when the interface reports status Up; false when the platform reports Unknown (ranked after Up ones).</param>
public sealed record LanCandidate(string Address, NetworkInterfaceType Type, string Name, bool HasGateway, bool IsUp = true);

/// <summary>
/// What one network interface told us. The three queries are functions so that each one can fail on its own (some Android
/// builds throw for single interfaces) without losing the other interfaces.
/// </summary>
/// <param name="Name">Interface name.</param>
/// <param name="Type">Interface type.</param>
/// <param name="Status">Operational status.</param>
/// <param name="Ipv4">The IPv4 addresses.</param>
/// <param name="HasGateway">Whether an IPv4 default gateway exists.</param>
internal sealed record NicProbe(string Name, NetworkInterfaceType Type, OperationalStatus Status, Func<IReadOnlyList<string>> Ipv4, Func<bool> HasGateway);

/// <summary>
/// Result of reading the interfaces: the candidates and ONE diagnostic line (names, types, addresses; never a token).
/// </summary>
/// <param name="Candidates">The addresses found.</param>
/// <param name="Diagnostics">One line for the trace that says why an interface was or was not used.</param>
public sealed record AddressScan(IReadOnlyList<LanCandidate> Candidates, string Diagnostics);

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
    /// Reads the IPv4 addresses of the network interfaces (see <see cref="Scan()"/>); only the candidates.
    /// </summary>
    public static IReadOnlyList<LanCandidate> GetCandidates() => Scan().Candidates;

    /// <summary>
    /// Reads the system interfaces, with the route based fallback.
    /// </summary>
    public static AddressScan Scan() => Scan(SystemInterfaces, RouteAddress);

    /// <summary>
    /// Reads the interfaces defensively: every interface and every query is guarded on its own, status Unknown is accepted
    /// (ranked after Up), and when no usable address is left the address of the default route is tried.
    /// </summary>
    /// <param name="interfaces">Enumerates the interfaces (the seam for tests).</param>
    /// <param name="routeAddress">Returns the local address the OS would use towards the outside, or null.</param>
    internal static AddressScan Scan(Func<IReadOnlyList<NicProbe>> interfaces, Func<string?> routeAddress)
    {
        var candidates = new List<LanCandidate>();
        var lines = new List<string>();
        IReadOnlyList<NicProbe> probes;
        try
        {
            probes = interfaces();
        }
        catch (Exception ex)
        {
            probes = [];
            lines.Add($"enumeration failed ({ex.GetType().Name})");
        }

        foreach (var nic in probes)
        {
            ReadInterface(nic, candidates, lines);
        }

        var fallback = "not needed";
        if (PickBest(candidates).Count == 0)
        {
            fallback = TryFallback(routeAddress, candidates);
        }

        lines.Add($"fallback={fallback}");
        return new AddressScan(candidates, "addresses: " + string.Join("; ", lines));
    }

    /// <summary>
    /// Reads one interface; failures end up in the diagnostic line, never as an exception.
    /// </summary>
    private static void ReadInterface(NicProbe nic, List<LanCandidate> candidates, List<string> lines)
    {
        var error = "-";
        var addresses = new List<string>();
        var gateway = "?";
        var hasGateway = false;
        try
        {
            addresses.AddRange(nic.Ipv4());
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name;
        }

        try
        {
            hasGateway = nic.HasGateway();
            gateway = hasGateway ? "yes" : "no";
        }
        catch (Exception ex)
        {
            error = error == "-" ? ex.GetType().Name : error + "," + ex.GetType().Name; // a failing gateway query keeps the addresses
        }

        lines.Add($"{nic.Name} type={nic.Type} status={nic.Status} ipv4={addresses.Count} gw={gateway} err={error}");
        if ((nic.Status is OperationalStatus.Up or OperationalStatus.Unknown) && nic.Type != NetworkInterfaceType.Loopback)
        {
            candidates.AddRange(addresses.Select(a => new LanCandidate(a, nic.Type, nic.Name, hasGateway, nic.Status == OperationalStatus.Up)));
        }
    }

    /// <summary>
    /// Adds the route address when it passes the usual filter and is in a private range; returns a short text for the diagnostics.
    /// </summary>
    private static string TryFallback(Func<string?> routeAddress, List<LanCandidate> candidates)
    {
        string? address;
        try
        {
            address = routeAddress();
        }
        catch (Exception ex)
        {
            return "failed(" + ex.GetType().Name + ")";
        }

        if (address is null)
        {
            return "none";
        }

        var candidate = new LanCandidate(address, NetworkInterfaceType.Unknown, "route", false, false);
        if (!IsUsable(candidate) || !IsPrivate(address))
        {
            return "rejected(" + address + ")";
        }

        candidates.Add(candidate);
        return "used(" + address + ")";
    }

    /// <summary>
    /// The interfaces of the system. Name, type and status are read per interface and guarded, so one broken interface is skipped
    /// with a marker instead of failing the whole enumeration.
    /// </summary>
    private static IReadOnlyList<NicProbe> SystemInterfaces()
    {
        var result = new List<NicProbe>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            var name = SafeRead(() => nic.Name, "?");
            var type = SafeRead(() => nic.NetworkInterfaceType, NetworkInterfaceType.Unknown);
            var status = SafeRead(() => nic.OperationalStatus, OperationalStatus.Unknown);
            result.Add(new NicProbe(
                name,
                type,
                status,
                () => nic.GetIPProperties().UnicastAddresses
                    .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(a => a.Address.ToString())
                    .ToList(),
                () => nic.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))));
        }

        return result;
    }

    private static T SafeRead<T>(Func<T> read, T fallback)
    {
        try
        {
            return read();
        }
        catch (Exception)
        {
            return fallback;
        }
    }

    /// <summary>
    /// The local address the OS would use to reach the outside: a UDP socket "connected" to a documentation address (RFC 5737);
    /// connecting a UDP socket only selects the route, no packet is sent.
    /// </summary>
    private static string? RouteAddress()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Connect(new IPEndPoint(IPAddress.Parse("192.0.2.1"), 9));
        return (socket.LocalEndPoint as IPEndPoint)?.Address.ToString();
    }

    /// <summary>
    /// Drops addresses nobody else can use (loopback, link-local 169.254/16, virtual, tunnel and mobile data interfaces, duplicates)
    /// and orders the rest: Wi-Fi/Ethernet first (on Android the gateway query throws PlatformNotSupportedException, so the gateway is unknown there), then default gateway, then private
    /// ranges, then the original order.
    /// </summary>
    /// <param name="candidates">The addresses of this device.</param>
    /// <returns>The usable addresses, best first; empty if there is none.</returns>
    public static IReadOnlyList<LanCandidate> PickBest(IEnumerable<LanCandidate> candidates) =>
        candidates
            .Where(IsUsable)
            .DistinctBy(c => c.Address)
            .Select((c, index) => (Candidate: c, Index: index))
            .OrderByDescending(x => x.Candidate.IsUp)
            .ThenByDescending(x => x.Candidate.Type is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet)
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
