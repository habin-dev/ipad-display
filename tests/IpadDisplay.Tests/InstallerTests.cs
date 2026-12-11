using IpadDisplay.Core.Capture;

namespace IpadDisplay.Tests;

public class InstallerTests
{
    // Shape of the file shipped with Virtual Display Driver 26.x (shortened).
    private const string Shipped = """
        <?xml version='1.0' encoding='utf-8'?>
        <!-- Virtual Display Driver (HDR) - Minimal Configuration File -->
        <vdd_settings>

            <!-- === BASIC DRIVER CONFIGURATION === -->
            <monitors>
                <count>1</count>
            </monitors>

            <global>
                <!-- Global refresh rates - applied to all resolutions -->
                <g_refresh_rate>60</g_refresh_rate>
                <g_refresh_rate>90</g_refresh_rate>
                <g_refresh_rate>144</g_refresh_rate>
            </global>

            <resolutions>
                <resolution>
                    <width>1920</width>
                    <height>1080</height>
                    <refresh_rate>60</refresh_rate>
                </resolution>
                <resolution>
                    <width>2752</width>
                    <height>2064</height>
                    <refresh_rate>60</refresh_rate>
                </resolution>
            </resolutions>

            <colour>
                <ColourFormat>RGB</ColourFormat> <!-- Options: RGB, YCbCr444 -->
            </colour>
        </vdd_settings>
        """;

    [Fact]
    public void AddsMissingIpadModesAndKeepsTheRestOfTheFile()
    {
        var updated = VddSettings.Ensure(Shipped, VddSettings.IpadModes(), VddSettings.RefreshRates, out var added);
        Assert.NotNull(updated);

        var res = VddSettings.Resolutions(updated!);
        foreach (var m in VddSettings.IpadModes()) Assert.Contains(m, res);
        Assert.Contains((1920, 1080), res);
        Assert.Single(res, r => r == (2752, 2064)); // already there: not duplicated
        // 19 sizes x 4 rates would exceed the budget: the rates we do not need are dropped.
        Assert.Equal(new[] { 60, 120 }, VddSettings.GlobalRefreshRates(updated!));
        Assert.Contains("-90 Hz", added);
        Assert.Contains("-144 Hz", added);
        Assert.True(VddSettings.Resolutions(updated!).Count * 2 <= VddSettings.MaxModes);

        Assert.Contains("120 Hz", added);
        Assert.Contains("2064x2752", added);
        Assert.DoesNotContain("2752x2064", added);
        Assert.Equal(VddSettings.IpadModes().Count() - 1 + 1 + 2, added.Count); // all but 2752x2064, +120 Hz, -90/-144 Hz
        Assert.Contains("2752x1936", added);

        // Comments and unrelated settings survive; the result is still a valid settings file.
        Assert.Contains("<!-- Global refresh rates - applied to all resolutions -->", updated);
        Assert.Contains("<ColourFormat>RGB</ColourFormat> <!-- Options: RGB, YCbCr444 -->", updated);
        Assert.StartsWith("<?xml", updated);
        Assert.Contains("<!-- Virtual Display Driver (HDR) - Minimal Configuration File -->", updated);
        Assert.Contains("\n        <resolution>\n            <width>2064</width>", updated.Replace("\r", ""));

        // Second run: nothing left to do.
        Assert.Null(VddSettings.Ensure(updated!, VddSettings.IpadModes(), VddSettings.RefreshRates, out var again));
        Assert.Empty(again);
    }

    [Fact]
    public void AddsOneUnusualSizeAndCreatesMissingSections()
    {
        var updated = VddSettings.Ensure("<vdd_settings><monitors><count>1</count></monitors></vdd_settings>",
            new[] { (2752, 1936) }, new[] { 60 }, out var added);
        Assert.Equal(new[] { "60 Hz", "2752x1936" }, added);
        Assert.Equal(new[] { (2752, 1936) }, VddSettings.Resolutions(updated!));
        Assert.Equal(new[] { 60 }, VddSettings.GlobalRefreshRates(updated!));

        var fromTemplate = VddSettings.Ensure(VddSettings.MinimalTemplate, VddSettings.IpadModes(), VddSettings.RefreshRates, out _);
        Assert.Equal(VddSettings.IpadModes().Count() + 1, VddSettings.Resolutions(fromTemplate!).Count);

        Assert.Throws<FormatException>(() => VddSettings.Ensure("<other/>", new[] { (1, 1) }, new[] { 60 }, out _));
    }

    [Fact]
    public void KeepsTheModeCountSmallEnoughForTheDriver()
    {
        // The real 26.x file: 3 sizes, global rates 60/90/120/144/165/240. With all iPad sizes that made
        // 147 modes and the driver created no monitor ("Input buffer is too small for target modes").
        var shipped = "<vdd_settings><global><g_refresh_rate>60</g_refresh_rate><g_refresh_rate>90</g_refresh_rate>" +
            "<g_refresh_rate>120</g_refresh_rate><g_refresh_rate>144</g_refresh_rate><g_refresh_rate>165</g_refresh_rate>" +
            "<g_refresh_rate>240</g_refresh_rate></global><resolutions>" +
            "<resolution><width>1920</width><height>1080</height><refresh_rate>60</refresh_rate></resolution>" +
            "<resolution><width>2560</width><height>1440</height><refresh_rate>60</refresh_rate></resolution>" +
            "<resolution><width>3840</width><height>2160</height><refresh_rate>60</refresh_rate></resolution>" +
            "</resolutions></vdd_settings>";
        var updated = VddSettings.Ensure(shipped, VddSettings.IpadModes(), VddSettings.RefreshRates, out _)!;
        var modes = VddSettings.Resolutions(updated).Count * VddSettings.GlobalRefreshRates(updated).Count;
        Assert.Equal(42, modes);

        // A file already broken by the first installer version is repaired even with nothing to add.
        var broken = shipped.Replace("</resolutions>", string.Concat(VddSettings.IpadModes().Select(m =>
            $"<resolution><width>{m.Width}</width><height>{m.Height}</height><refresh_rate>60</refresh_rate></resolution>")) + "</resolutions>");
        var repaired = VddSettings.Ensure(broken, VddSettings.IpadModes(), VddSettings.RefreshRates, out var changes);
        Assert.NotNull(repaired);
        Assert.Equal(new[] { "-90 Hz", "-144 Hz", "-165 Hz", "-240 Hz" }, changes);
        Assert.Equal(new[] { 60, 120 }, VddSettings.GlobalRefreshRates(repaired!));

        // Few sizes: the user's other rates stay.
        Assert.Null(VddSettings.Ensure(shipped, new[] { (1920, 1080) }, VddSettings.RefreshRates, out _));
    }

    [Fact]
    public void SummaryCountsModesAndWarnsAboveTheLimit()
    {
        Assert.Equal("2 resolutions x 3 refresh rates = 6 modes (limit 64), gpu: -", VddSettings.Summary(Shipped));

        var many = string.Concat(Enumerable.Range(1, 30).Select(i => $"<resolution><width>{1000 + i}</width><height>800</height></resolution>"));
        var xml = $"<vdd_settings><gpu><friendlyname>Intel(R) Iris(R) Xe Graphics</friendlyname></gpu><global><g_refresh_rate>60</g_refresh_rate><g_refresh_rate>120</g_refresh_rate><g_refresh_rate>144</g_refresh_rate></global><resolutions>{many}</resolutions></vdd_settings>";
        var summary = VddSettings.Summary(xml);
        Assert.Contains("= 90 modes", summary);
        Assert.Contains("TOO MANY", summary);
        Assert.EndsWith("gpu: Intel(R) Iris(R) Xe Graphics", summary);

        Assert.StartsWith("unreadable", VddSettings.Summary("<broken"));
    }
}
