using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace OpenRemote.Core.Network;

/// <summary>
/// Builds and broadcasts standard 102-byte UDP Wake-on-LAN magic packets.
/// </summary>
public static partial class WakeOnLan
{
    [GeneratedRegex("[^0-9A-Fa-f]")]
    private static partial Regex NonHexRegex();

    public static byte[] BuildMagicPacket(string macAddress)
    {
        var hex = NonHexRegex().Replace(macAddress ?? string.Empty, string.Empty);
        if (hex.Length != 12)
            throw new ArgumentException("MAC address must contain exactly 12 hex digits.", nameof(macAddress));

        var mac = Convert.FromHexString(hex);
        var packet = new byte[102];
        for (int i = 0; i < 6; i++) packet[i] = 0xFF;
        for (int i = 0; i < 16; i++) Buffer.BlockCopy(mac, 0, packet, 6 + i * 6, 6);
        return packet;
    }

    public static void Send(string macAddress, int port = 9)
    {
        var packet = BuildMagicPacket(macAddress);
        using var udp = new UdpClient { EnableBroadcast = true };
        udp.Send(packet, packet.Length, new IPEndPoint(IPAddress.Broadcast, Math.Clamp(port, 1, 65535)));
    }
}
