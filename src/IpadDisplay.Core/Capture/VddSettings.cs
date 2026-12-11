using System.Globalization;
using System.Xml.Linq;

namespace IpadDisplay.Core.Capture;

/// <summary>
/// Reads and extends the open-source Virtual Display Driver's vdd_settings.xml. The driver only offers the
/// resolutions listed there (each combined with every "g_refresh_rate"), so the installer pre-fills the
/// iPad sizes and the host adds a missing one when an unusual iPad connects. Comments and layout are kept.
/// </summary>
public static class VddSettings
{
    /// <summary>Where the driver looks for its settings unless HKLM\SOFTWARE\MikeTheTech\VirtualDisplayDriver VDDPATH says otherwise.</summary>
    public const string DefaultDirectory = @"C:\VirtualDisplayDriver";
    public const string FileName = "vdd_settings.xml";

    /// <summary>
    /// Full-screen sizes (device pixels, landscape) of current and recent iPads. Both orientations are added.
    /// </summary>
    public static readonly IReadOnlyList<(int Width, int Height, string Models)> IpadResolutions = new[]
    {
        (2752, 2064, "iPad Pro 13\" (M4/M5)"),
        (2732, 2048, "iPad Pro 12.9\", iPad Air 13\""),
        (2420, 1668, "iPad Pro 11\" (M4/M5)"),
        (2388, 1668, "iPad Pro 11\", iPad Air 11\""),
        (2360, 1640, "iPad Air 10.9\", iPad (10th gen, A16)"),
        (2266, 1488, "iPad mini (6th gen, A17 Pro)"),
        (2160, 1620, "iPad (7th-9th gen)"),
        (2048, 1536, "older iPads"),
    };

    /// <summary>Refresh rates the host needs (60 Hz, and 120 Hz for the ProMotion experiment).</summary>
    public static readonly IReadOnlyList<int> RefreshRates = new[] { 60, 120 };

    /// <summary>
    /// Sizes measured on real iPads when the home-screen app cannot go full screen and draws below the
    /// status bar (iPad Pro 13" M4: landscape 2752x1936, portrait 2064x2624). Exact orientation as given.
    /// </summary>
    public static readonly IReadOnlyList<(int Width, int Height)> MeasuredAppModes = new[]
    {
        (2752, 1936), (2064, 2624),
    };

    /// <summary>Every iPad size in both orientations, plus the measured app sizes.</summary>
    public static IEnumerable<(int Width, int Height)> IpadModes() =>
        IpadResolutions.SelectMany(r => new[] { (r.Width, r.Height), (r.Height, r.Width) }).Concat(MeasuredAppModes);

    /// <summary>A minimal settings file for when the driver package came without one.</summary>
    public const string MinimalTemplate = """
        <?xml version='1.0' encoding='utf-8'?>
        <vdd_settings>
            <monitors>
                <count>1</count>
            </monitors>
            <gpu>
                <friendlyname>default</friendlyname>
            </gpu>
            <global>
                <g_refresh_rate>60</g_refresh_rate>
                <g_refresh_rate>120</g_refresh_rate>
            </global>
            <resolutions>
                <resolution>
                    <width>1920</width>
                    <height>1080</height>
                    <refresh_rate>60</refresh_rate>
                </resolution>
            </resolutions>
        </vdd_settings>
        """;

    /// <summary>
    /// Upper bound for resolutions x global refresh rates. 147 modes made the driver fail to create its
    /// monitor on a real laptop; 42 worked.
    /// </summary>
    public const int MaxModes = 64;

    /// <summary>
    /// One-line summary for diagnostics: mode count against the driver's limit and the GPU it renders on,
    /// e.g. "10 resolutions x 2 refresh rates = 20 modes (limit 64), gpu: default".
    /// </summary>
    public static string Summary(string xml)
    {
        try
        {
            var res = Resolutions(xml).Distinct().Count();
            var rates = GlobalRefreshRates(xml).Distinct().Count();
            var gpu = XDocument.Parse(xml).Descendants("friendlyname").FirstOrDefault()?.Value.Trim();
            var modes = res * rates;
            return $"{res} resolutions x {rates} refresh rates = {modes} modes (limit {MaxModes}{(modes > MaxModes ? ", TOO MANY: the driver creates no monitor" : "")}), gpu: {(string.IsNullOrEmpty(gpu) ? "-" : gpu)}";
        }
        catch (Exception ex)
        {
            return "unreadable: " + ex.Message;
        }
    }

    /// <summary>Resolutions listed in the file.</summary>
    public static IReadOnlyList<(int Width, int Height)> Resolutions(string xml)
    {
        var doc = XDocument.Parse(xml);
        return doc.Root?.Element("resolutions")?.Elements("resolution")
            .Select(r => (Int(r.Element("width")), Int(r.Element("height"))))
            .Where(r => r.Item1 > 0 && r.Item2 > 0)
            .ToList() ?? new List<(int, int)>();
    }

    /// <summary>Global refresh rates listed in the file.</summary>
    public static IReadOnlyList<int> GlobalRefreshRates(string xml)
    {
        var doc = XDocument.Parse(xml);
        return doc.Root?.Element("global")?.Elements("g_refresh_rate").Select(Int).Where(x => x > 0).ToList() ?? new List<int>();
    }

    /// <summary>
    /// Adds the missing resolutions and global refresh rates. Returns the new file text, or null when nothing
    /// had to change. <paramref name="added"/> lists what was added (e.g. "2752x2064", "120 Hz") and the
    /// global refresh rates removed to stay under <see cref="MaxModes"/> (e.g. "-144 Hz").
    /// </summary>
    public static string? Ensure(string xml, IEnumerable<(int Width, int Height)> resolutions, IEnumerable<int> refreshRates, out List<string> added)
    {
        added = new List<string>();
        var doc = XDocument.Parse(xml, LoadOptions.PreserveWhitespace);
        var root = doc.Root ?? throw new FormatException("vdd_settings.xml has no root element");
        if (root.Name.LocalName != "vdd_settings") throw new FormatException($"unexpected root element <{root.Name.LocalName}>");

        var global = root.Element("global");
        if (global == null)
        {
            global = new XElement("global");
            Insert(root, global, "    ");
        }
        var rates = global.Elements("g_refresh_rate").Select(Int).ToHashSet();
        foreach (var hz in refreshRates.Distinct())
        {
            if (hz <= 0 || rates.Contains(hz)) continue;
            Insert(global, new XElement("g_refresh_rate", hz.ToString(CultureInfo.InvariantCulture)), "        ");
            rates.Add(hz);
            added.Add($"{hz} Hz");
        }

        var list = root.Element("resolutions");
        if (list == null)
        {
            list = new XElement("resolutions");
            Insert(root, list, "    ");
        }
        var have = list.Elements("resolution").Select(r => (Int(r.Element("width")), Int(r.Element("height")))).ToHashSet();
        var baseHz = rates.Contains(60) ? 60 : rates.Count > 0 ? rates.Min() : 60;
        foreach (var (w, h) in resolutions.Distinct())
        {
            if (w <= 0 || h <= 0 || have.Contains((w, h))) continue;
            var e = new XElement("resolution",
                new XText("\n            "), new XElement("width", w.ToString(CultureInfo.InvariantCulture)),
                new XText("\n            "), new XElement("height", h.ToString(CultureInfo.InvariantCulture)),
                new XText("\n            "), new XElement("refresh_rate", baseHz.ToString(CultureInfo.InvariantCulture)),
                new XText("\n        "));
            Insert(list, e, "        ");
            have.Add((w, h));
            added.Add($"{w}x{h}");
        }

        // Every resolution is offered at every global rate. Too many modes and Windows' mode buffer overflows:
        // the driver then logs "Input buffer is too small for target modes" and creates no monitor at all
        // (seen with 21 sizes x 6 rates = 147 modes). Drop the rates we do not need until it fits.
        var needed = refreshRates.Where(hz => hz > 0).ToHashSet();
        if (have.Count * rates.Count > MaxModes)
        {
            foreach (var e in global.Elements("g_refresh_rate").Where(e => !needed.Contains(Int(e))).ToList())
            {
                if (e.PreviousNode is XText ws && string.IsNullOrWhiteSpace(ws.Value)) ws.Remove();
                e.Remove();
                rates.Remove(Int(e));
                added.Add($"-{Int(e)} Hz");
            }
        }

        if (added.Count == 0) return null;
        var decl = doc.Declaration != null ? doc.Declaration + "\n" : "";
        return decl + string.Join("\n", doc.Nodes().Select(n => n.ToString(SaveOptions.DisableFormatting))) + "\n";
    }

    /// <summary>Appends a child after the last element child, keeping the file's indentation style.</summary>
    private static void Insert(XElement parent, XElement child, string indent)
    {
        var last = parent.Elements().LastOrDefault();
        if (last != null)
        {
            last.AddAfterSelf(new XText("\n" + indent), child);
            return;
        }
        var closingIndent = indent.Length >= 4 ? indent[..^4] : "";
        parent.RemoveNodes();
        parent.Add(new XText("\n" + indent), child, new XText("\n" + closingIndent));
    }

    private static int Int(XElement? e) =>
        e != null && int.TryParse(e.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;
}
