using IpadDisplay.Core.Config;

namespace IpadDisplay.Core.Capture;

/// <summary>A monitor as seen by DXGI (what ddagrab captures) plus Windows display-device info.</summary>
public sealed record DisplayOutput(
    string DeviceName,        // \\.\DISPLAY3
    int AdapterIndex,         // DXGI adapter that enumerates this output (ddagrab device)
    int OutputIndex,          // DXGI output index on that adapter (ddagrab output_idx)
    string AdapterName,       // DXGI adapter description (the GPU that renders it)
    string DriverName,        // EnumDisplayDevices adapter string (e.g. the virtual display driver's name)
    string MonitorName,       // EnumDisplayDevices monitor string
    int Width,
    int Height,
    int RefreshHz,
    int X,
    int Y,
    bool Primary)
{
    /// <summary>
    /// Heuristic: indirect-display (IddCx) virtual monitors, e.g. the open-source "Virtual Display Driver".
    /// The DXGI adapter is the GPU that renders them, so look at the display-device/driver and monitor names.
    /// </summary>
    public bool IsVirtual => LooksVirtual(DriverName, MonitorName);

    public static bool LooksVirtual(string? driverName, string? monitorName) => VirtualMarkers.Any(m =>
        (driverName ?? "").Contains(m, StringComparison.OrdinalIgnoreCase) || (monitorName ?? "").Contains(m, StringComparison.OrdinalIgnoreCase));

    internal static readonly string[] VirtualMarkers =
    {
        "Virtual Display", "VirtualDisplay", "IddSample", "Indirect Display", "MttVDD", "Virtual Monitor", "VDD by MTT",
    };

    public string ShortName => DeviceName.Replace(@"\\.\", "");

    public string Describe() =>
        $"{ShortName} {Width}x{Height}@{RefreshHz}Hz{(Primary ? " primary" : "")}{(IsVirtual ? " virtual" : "")} " +
        $"[{(string.IsNullOrEmpty(DriverName) ? AdapterName : DriverName)}] (dxgi {AdapterIndex}:{OutputIndex})";
}

public readonly record struct DisplayMode(int Width, int Height, int RefreshHz)
{
    public override string ToString() => $"{Width}x{Height}@{RefreshHz}Hz";
}

/// <summary>Windows display enumeration and mode switching (implemented by the Windows host).</summary>
public interface IDisplayProvider
{
    /// <summary>Monitors attached to the desktop (what can be captured).</summary>
    IReadOnlyList<DisplayOutput> GetDisplays();
    IReadOnlyList<DisplayMode> GetModes(string deviceName);
    bool TrySetMode(string deviceName, DisplayMode mode, out string error);

    /// <summary>Virtual-display devices that exist but are currently detached from the desktop.</summary>
    IReadOnlyList<string> GetDetachedVirtualDevices();

    /// <summary>Attach a detached display to the desktop at (x, y) with the given mode.</summary>
    bool TryAttach(string deviceName, DisplayMode mode, int x, int y, out string error);

    /// <summary>Detach a display from the desktop (like "Disconnect this display" in Windows settings).</summary>
    bool TryDetach(string deviceName, out string error);
}

public sealed record DisplayChoice(DisplayOutput? Display, string Reason, string? Warning);

/// <summary>
/// Picks the monitor to capture from the "Display" setting:
///   "auto"        virtual display if there is one, else the primary monitor   (default)
///   "primary"     the primary monitor
///   "DISPLAY3" / "\\.\DISPLAY3"   that monitor
///   "index:N"     DXGI output N of the first adapter (the P0 behaviour / legacy OutputIndex)
/// </summary>
public static class DisplaySelector
{
    public static DisplayChoice Choose(string? setting, IReadOnlyList<DisplayOutput> displays)
    {
        setting = string.IsNullOrWhiteSpace(setting) ? "auto" : setting.Trim();
        if (displays.Count == 0) return new DisplayChoice(null, "no displays enumerated", "모니터 목록을 가져오지 못했습니다.");

        DisplayOutput? Primary() => displays.FirstOrDefault(d => d.Primary) ?? displays[0];

        if (setting.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            var v = displays.Where(d => d.IsVirtual).OrderBy(d => d.DeviceName, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
            return v != null
                ? new DisplayChoice(v, "auto: virtual display", null)
                : new DisplayChoice(Primary(), "auto: no virtual display, mirroring the primary monitor", null);
        }
        if (setting.Equals("primary", StringComparison.OrdinalIgnoreCase))
            return new DisplayChoice(Primary(), "primary monitor", null);
        if (setting.StartsWith("index:", StringComparison.OrdinalIgnoreCase) && int.TryParse(setting[6..], out var idx))
        {
            var byIdx = displays.FirstOrDefault(d => d.AdapterIndex == 0 && d.OutputIndex == idx);
            return byIdx != null
                ? new DisplayChoice(byIdx, $"index {idx}", null)
                : new DisplayChoice(Primary(), "primary monitor (fallback)", $"설정한 출력 index:{idx}가 없어 주 모니터를 캡처합니다.");
        }
        var name = setting.Replace(@"\\.\", "");
        var byName = displays.FirstOrDefault(d => d.ShortName.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (byName != null) return new DisplayChoice(byName, $"configured {byName.ShortName}", null);

        var fallback = Choose("auto", displays);
        return fallback with { Reason = fallback.Reason + " (fallback)", Warning = $"설정한 모니터 '{setting}'가 없어 자동 선택했습니다." };
    }

    /// <summary>
    /// Resolution that maps 1:1 onto the iPad (device pixels): the drawable canvas size when the client reports
    /// it (it excludes the status bar unless the app is fullscreen), else the screen in its current orientation.
    /// </summary>
    public static (int Width, int Height)? DesiredResolution(int screenW, int screenH, int viewportW, int viewportH, int canvasW = 0, int canvasH = 0)
    {
        if (canvasW >= 320 && canvasH >= 320) return (canvasW, canvasH);
        if (screenW <= 0 || screenH <= 0) return null;
        int longSide = Math.Max(screenW, screenH), shortSide = Math.Min(screenW, screenH);
        bool landscape = viewportW <= 0 || viewportH <= 0 || viewportW >= viewportH;
        return landscape ? (longSide, shortSide) : (shortSide, longSide);
    }

    /// <summary>
    /// Mode with exactly that resolution whose refresh rate matches the capture frame rate; otherwise the
    /// lowest rate above it, otherwise the highest below it. (A virtual display refreshing faster than we
    /// capture only costs GPU time; the driver's global refresh list often offers 60..244 Hz for every size.)
    /// </summary>
    public static DisplayMode? PickMode(IReadOnlyList<DisplayMode> modes, int width, int height, int preferredHz)
    {
        var candidates = modes.Where(m => m.Width == width && m.Height == height).ToList();
        if (candidates.Count == 0) return null;
        var exact = candidates.FirstOrDefault(m => m.RefreshHz == preferredHz);
        if (exact.Width != 0) return exact;
        var above = candidates.Where(m => m.RefreshHz > preferredHz).OrderBy(m => m.RefreshHz).FirstOrDefault();
        return above.Width != 0 ? above : candidates.OrderByDescending(m => m.RefreshHz).First();
    }
}

public static class HostOptionsDisplayExtensions
{
    /// <summary>The effective "Display" setting, honouring the legacy OutputIndex option.</summary>
    public static string EffectiveDisplaySetting(this HostOptions o) =>
        !string.IsNullOrWhiteSpace(o.Display) ? o.Display : o.OutputIndex != 0 ? $"index:{o.OutputIndex}" : "auto";
}

/// <summary>DXGI adapter and output index for ddagrab.</summary>
public readonly record struct CaptureTarget(int Adapter, int Output);
