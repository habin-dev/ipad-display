using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace IpadDisplay.Core.Web;

public static class NetworkInfo
{
    public sealed record LocalAddress(IPAddress Address, string InterfaceName, string InterfaceType);

    /// <summary>IPv4 addresses of all up interfaces (including 169.254.x.x for a direct USB-C Ethernet cable).</summary>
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
                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    list.Add(new LocalAddress(ua.Address, ni.Name, ni.NetworkInterfaceType.ToString()));
                }
            }
        }
        catch { }
        return list;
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
