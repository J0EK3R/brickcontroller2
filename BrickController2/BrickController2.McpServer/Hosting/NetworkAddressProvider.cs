// Finds the IPv4 addresses of this device on the local network for the status line.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace BrickController2.McpServer.Hosting;

/// <summary>
/// Provides the addresses a client on the LAN can use to reach the server.
/// </summary>
public static class NetworkAddressProvider
{
    /// <summary>
    /// Returns the IPv4 addresses of all active, non-loopback network interfaces.
    /// </summary>
    public static IReadOnlyList<string> GetLanAddresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.Address.ToString())
                .Distinct()
                .ToList();
        }
        catch (Exception)
        {
            // Some platforms deny the query; the status line then just shows "localhost".
            return [];
        }
    }
}
