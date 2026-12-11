using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace IpadDisplay.Core.Web;

public static class NetworkInfo
{
    public sealed record LocalAddress(IPAddress Address, string InterfaceName, string InterfaceType,
        string Description = "", bool HasGateway = false);

    private static readonly string[] VirtualAdapterWords =
    {
        "vEthernet", "Hyper-V", "VMware", "VirtualBox", "WSL", "Docker", "Npcap", "Loopback", "TAP-", "Wintun",
        "WireGuard", "OpenVPN", "ZeroTier", "Hamachi", "Bluetooth", "Virtual Adapter", "VPN",
    };

    /// <summary>
    /// How likely the iPad can reach this address; lower is better. Wi-Fi/Ethernet with a default gateway
    /// (the router the iPad is also on) first, then other real adapters, then link-local (169.254, USB-C
    /// direct cable), and last virtual adapters (Hyper-V/WSL/Docker/VPN), which an iPad never reaches.
    /// </summary>
    public static int Rank(LocalAddress a)
    {
        var text = a.InterfaceName + " " + a.Description;
        if (VirtualAdapterWords.Any(w => text.Contains(w, StringComparison.OrdinalIgnoreCase)) || a.InterfaceType == "Tunnel") return 4;
        if (a.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal)) return 3;
        bool physical = a.InterfaceType is "Wireless80211" or "Ethernet" or "GigabitEthernet" or "FastEthernetT" or "FastEthernetFx";
        if (a.HasGateway) return physical ? 0 : 1;
        return 2;
    }

    /// <summary>
    /// IPv4 addresses of all up interfaces (including 169.254.x.x for a direct USB-C Ethernet cable), the
    /// address an iPad is most likely to reach first (see <see cref="Rank"/>).
    /// </summary>
    public static IReadOnlyList<LocalAddress> LocalIPv4()
    {
        var list = new List<LocalAddress>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                IPInterfaceProperties props;
                try { props = ni.GetIPProperties(); } catch { continue; }
                bool gateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    list.Add(new LocalAddress(ua.Address, ni.Name, ni.NetworkInterfaceType.ToString(), ni.Description, gateway));
                }
            }
        }
        catch { }
        return list.OrderBy(Rank).ToList();
    }

    public static string HostName()
    {
        try { return Dns.GetHostName(); } catch { return Environment.MachineName; }
    }

    public static IEnumerable<string> CertificateDnsNames()
    {
        var host = HostName().ToLowerInvariant();
        yield return "localhost";
        yield return host;
        if (!host.EndsWith(".local", StringComparison.Ordinal)) yield return host + ".local";
    }

    public static IEnumerable<IPAddress> CertificateIps()
    {
        yield return IPAddress.Loopback;
        foreach (var a in LocalIPv4()) yield return a.Address;
    }

    /// <summary>Loopback, RFC 1918, link-local, CGNAT (100.64/10, used by Tailscale), IPv6 ULA/link-local.</summary>
    public static bool IsLanAddress(IPAddress? ip)
    {
        if (ip == null) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 10
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
        }
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = ip.GetAddressBytes();
            return ip.IsIPv6LinkLocal || (b[0] & 0xFE) == 0xFC;
        }
        return false;
    }

    public static bool IsLoopback(IPAddress? ip)
    {
        if (ip == null) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        return IPAddress.IsLoopback(ip);
    }
}
