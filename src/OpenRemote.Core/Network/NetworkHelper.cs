using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace OpenRemote.Core.Network;

public sealed record NetworkAdapterAddress(string Name, string InterfaceType, string IpAddress, string MacAddress);

public static class NetworkHelper
{
    public static IReadOnlyList<NetworkAdapterAddress> GetLanAddresses()
    {
        var results = new List<NetworkAdapterAddress>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                var props = ni.GetIPProperties();
                var mac = string.Join(":", ni.GetPhysicalAddress().GetAddressBytes().Select(b => b.ToString("X2")));
                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (IPAddress.IsLoopback(ua.Address)) continue;
                    var ip = ua.Address.ToString();
                    if (ip.StartsWith("169.254.", StringComparison.Ordinal)) continue;
                    results.Add(new NetworkAdapterAddress(ni.Name, ni.NetworkInterfaceType.ToString(), ip, mac));
                }
            }
        }
        catch
        {
            // Ignore adapter enumeration failure.
        }

        // Prefer Wi-Fi / Ethernet over virtual adapters
        return results
            .OrderByDescending(a => a.InterfaceType.Contains("Wireless", StringComparison.OrdinalIgnoreCase) ? 2 :
                                    a.InterfaceType.Contains("Ethernet", StringComparison.OrdinalIgnoreCase) &&
                                    !a.Name.Contains("vEthernet", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ToList();
    }

    public static string? GetPrimaryLanIp() => GetLanAddresses().FirstOrDefault()?.IpAddress;
}
