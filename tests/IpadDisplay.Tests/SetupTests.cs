using IpadDisplay.Core.Web;

namespace IpadDisplay.Tests;

public class SetupTests
{
    [Fact]
    public void ProgressOnlyMovesForwardAndReportsTheFurthestIpad()
    {
        var p = new SetupProgress();
        var changes = 0;
        p.Changed += () => changes++;
        Assert.Equal((SetupProgress.Step.None, (string?)null), p.Latest);

        p.Report("192.168.0.23", SetupProgress.Step.SetupPageOpened);
        p.Report("192.168.0.23", SetupProgress.Step.CertificateTrusted);
        p.Report("192.168.0.23", SetupProgress.Step.SetupPageOpened); // reloading the setup page does not go back
        p.Report("192.168.0.40", SetupProgress.Step.SetupPageOpened);
        Assert.Equal((SetupProgress.Step.CertificateTrusted, "192.168.0.23"), p.Latest);
        Assert.Equal(3, changes);

        p.Report("192.168.0.40", SetupProgress.Step.DisplayOpened);
        Assert.Equal((SetupProgress.Step.DisplayOpened, "192.168.0.40"), p.Latest);
    }

    [Fact]
    public void QrCodeIsAPng()
    {
        var png = SetupProgress.QrPng("http://192.168.0.10:8080/setup");
        Assert.True(png.Length > 100);
        Assert.Equal(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' }, png[..4]);
    }

    [Fact]
    public void WifiAddressComesBeforeVirtualAdapters()
    {
        NetworkInfo.LocalAddress A(string ip, string name, string type, string desc = "", bool gw = false) =>
            new(System.Net.IPAddress.Parse(ip), name, type, desc, gw);
        var list = new[]
        {
            A("172.20.48.1", "vEthernet (WSL (Hyper-V firewall))", "Ethernet", "Hyper-V Virtual Ethernet Adapter"),
            A("192.168.56.1", "이더넷 3", "Ethernet", "VirtualBox Host-Only Ethernet Adapter"),
            A("169.254.3.4", "이더넷", "Ethernet", "Realtek USB GbE"),
            A("10.8.0.2", "OpenVPN", "Unknown", "TAP-Windows Adapter V9", true),
            A("192.168.0.23", "Wi-Fi", "Wireless80211", "Intel Wi-Fi 6E AX211", true),
        };
        var ordered = list.OrderBy(NetworkInfo.Rank).Select(a => a.Address.ToString()).ToList();
        Assert.Equal("192.168.0.23", ordered[0]);
        Assert.Equal("169.254.3.4", ordered[1]);
    }
}
