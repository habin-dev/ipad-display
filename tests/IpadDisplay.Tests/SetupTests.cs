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
}
