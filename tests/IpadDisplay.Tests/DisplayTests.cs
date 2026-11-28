using System.Text.Json;
using IpadDisplay.Core.Capture;
using IpadDisplay.Core.Config;
using IpadDisplay.Core.Media;
using Microsoft.Extensions.Logging.Abstractions;

namespace IpadDisplay.Tests;

internal sealed class FakeDisplays : IDisplayProvider
{
    public List<DisplayOutput> Displays { get; } = new();
    public Dictionary<string, List<DisplayMode>> Modes { get; } = new();
    public List<(string Device, DisplayMode Mode)> SetCalls { get; } = new();
    public bool FailSet { get; set; }

    public IReadOnlyList<DisplayOutput> GetDisplays() => Displays.ToList();
    public IReadOnlyList<DisplayMode> GetModes(string deviceName) => Modes.TryGetValue(deviceName, out var m) ? m : new List<DisplayMode>();

    public bool TrySetMode(string deviceName, DisplayMode mode, out string error)
    {
        SetCalls.Add((deviceName, mode));
        if (FailSet) { error = "DISP_CHANGE_FAILED"; return false; }
        var i = Displays.FindIndex(d => d.DeviceName == deviceName);
        Displays[i] = Displays[i] with { Width = mode.Width, Height = mode.Height, RefreshHz = mode.RefreshHz };
        error = "";
        return true;
    }
}

public class DisplayTests
{
    private static DisplayOutput Monitor(int n, int w, int h, bool primary = false, string driver = "NVIDIA GeForce RTX 4070", int adapter = 0) =>
        new($@"\\.\DISPLAY{n}", adapter, n - 1, "NVIDIA GeForce RTX 4070", driver, "Generic PnP Monitor", w, h, 60, primary ? 0 : 1920 * n, 0, primary);

    private static DisplayOutput Virtual(int n, int w = 1920, int h = 1080, int adapter = 0) =>
        Monitor(n, w, h, driver: "Virtual Display Driver", adapter: adapter) with { MonitorName = "VDD by MTT" };

    [Fact]
    public void AutoPrefersVirtualDisplayElsePrimary()
    {
        var displays = new[] { Monitor(1, 1920, 1080, primary: true), Monitor(2, 1080, 1920), Virtual(3) };
        Assert.Equal(@"\\.\DISPLAY3", DisplaySelector.Choose("auto", displays).Display!.DeviceName);
        Assert.Equal(@"\\.\DISPLAY1", DisplaySelector.Choose("auto", displays.Take(2).ToList()).Display!.DeviceName);
        Assert.Equal(@"\\.\DISPLAY1", DisplaySelector.Choose("primary", displays).Display!.DeviceName);
    }

    [Fact]
    public void ExplicitNamesIndexAndFallback()
    {
        var displays = new[] { Monitor(1, 1920, 1080, primary: true), Monitor(2, 1080, 1920), Virtual(3) };
        Assert.Equal(@"\\.\DISPLAY2", DisplaySelector.Choose("DISPLAY2", displays).Display!.DeviceName);
        Assert.Equal(@"\\.\DISPLAY2", DisplaySelector.Choose(@"\\.\display2", displays).Display!.DeviceName);
        Assert.Equal(@"\\.\DISPLAY2", DisplaySelector.Choose("index:1", displays).Display!.DeviceName);
        var missing = DisplaySelector.Choose("DISPLAY9", displays);
        Assert.Equal(@"\\.\DISPLAY3", missing.Display!.DeviceName);
        Assert.NotNull(missing.Warning);
    }

    [Theory]
    [InlineData(2064, 2752, 2752, 2064, 2752, 2064)] // landscape viewport
    [InlineData(2064, 2752, 2064, 2752, 2064, 2752)] // portrait viewport
    [InlineData(2752, 2064, 0, 0, 2752, 2064)]       // unknown viewport -> landscape
    public void DesiredResolutionFollowsOrientation(int sw, int sh, int vw, int vh, int ew, int eh) =>
        Assert.Equal((ew, eh), DisplaySelector.DesiredResolution(sw, sh, vw, vh));

    [Fact]
    public void DesiredResolutionPrefersDrawableCanvas()
    {
        // Below the status bar (not fullscreen) the canvas is shorter than the screen.
        Assert.Equal((2752, 2000), DisplaySelector.DesiredResolution(2064, 2752, 2752, 2000, 2752, 2000));
        Assert.Equal((2752, 2064), DisplaySelector.DesiredResolution(2064, 2752, 2752, 2064, 2752, 2064));
        Assert.Equal((2752, 2064), DisplaySelector.DesiredResolution(2064, 2752, 2752, 2064, 0, 0)); // older client
    }

    [Fact]
    public void PickModeMatchesCaptureFrameRate()
    {
        // Virtual Display Driver replicates its <global> refresh list (60..244 Hz) onto every resolution.
        var modes = new List<DisplayMode> { new(2752, 2064, 244), new(2752, 2064, 120), new(2752, 2064, 90), new(2752, 2064, 60), new(1920, 1080, 60) };
        Assert.Equal(new DisplayMode(2752, 2064, 60), DisplaySelector.PickMode(modes, 2752, 2064, 60));
        Assert.Equal(new DisplayMode(2752, 2064, 120), DisplaySelector.PickMode(modes, 2752, 2064, 100)); // next above
        Assert.Equal(new DisplayMode(2752, 2064, 244), DisplaySelector.PickMode(modes, 2752, 2064, 240));
        Assert.Equal(new DisplayMode(2752, 2064, 60), DisplaySelector.PickMode(new List<DisplayMode> { new(2752, 2064, 30), new(2752, 2064, 60) }, 2752, 2064, 75)); // highest below
        Assert.Null(DisplaySelector.PickMode(modes, 2064, 2752, 60));
    }

    private static JsonElement Screen(int w, int h, int vw, int vh) =>
        JsonDocument.Parse($"{{\"w\":{w},\"h\":{h},\"vw\":{vw},\"vh\":{vh}}}").RootElement.Clone();

    [Fact]
    public void SwitchesVirtualDisplayToIpadResolutionAndOrientation()
    {
        var fake = new FakeDisplays();
        fake.Displays.AddRange(new[] { Monitor(1, 1920, 1080, primary: true), Virtual(2) });
        fake.Modes[@"\\.\DISPLAY2"] = new() { new(1920, 1080, 60), new(2752, 2064, 60), new(2064, 2752, 60) };
        var dm = new DisplayManager(new HostOptions().Normalize(), fake, NullLogger.Instance);
        string? changed = null;
        dm.ModeChanged += c => changed = c;

        dm.OnClientScreen(Screen(2064, 2752, 2752, 2064));
        Assert.Equal((@"\\.\DISPLAY2", new DisplayMode(2752, 2064, 60)), fake.SetCalls.Single());
        Assert.NotNull(changed);
        Assert.Null(dm.ResolutionWarning);

        dm.OnClientScreen(Screen(2064, 2752, 2752, 2064)); // already matching: no call
        Assert.Single(fake.SetCalls);

        dm.OnClientScreen(Screen(2064, 2752, 2064, 2752)); // rotated to portrait
        Assert.Equal(new DisplayMode(2064, 2752, 60), fake.SetCalls[^1].Mode);
        Assert.Equal(new CaptureTarget(0, 1), dm.ResolveTarget());
    }

    [Fact]
    public void NeverChangesRealMonitorsAndReportsMissingModes()
    {
        var fake = new FakeDisplays();
        fake.Displays.Add(Monitor(1, 1920, 1080, primary: true));
        var dm = new DisplayManager(new HostOptions().Normalize(), fake, NullLogger.Instance);
        dm.OnClientScreen(Screen(2064, 2752, 2752, 2064));
        Assert.Empty(fake.SetCalls);
        Assert.Contains("미러링", dm.ResolutionWarning);

        fake.Displays.Add(Virtual(2));
        fake.Modes[@"\\.\DISPLAY2"] = new() { new(1920, 1080, 60) };
        dm.OnClientScreen(Screen(2064, 2752, 2752, 2064));
        Assert.Empty(fake.SetCalls);
        Assert.Contains("vdd_settings.xml", dm.ResolutionWarning);
    }

    [Fact]
    public void FailedSwitchIsNotRetriedImmediately()
    {
        var fake = new FakeDisplays { FailSet = true };
        fake.Displays.Add(Virtual(1));
        fake.Modes[@"\\.\DISPLAY1"] = new() { new(2752, 2064, 60) };
        var dm = new DisplayManager(new HostOptions().Normalize(), fake, NullLogger.Instance);
        dm.OnClientScreen(Screen(2064, 2752, 2752, 2064));
        dm.OnClientScreen(Screen(2064, 2752, 2752, 2064));
        Assert.Single(fake.SetCalls);
        Assert.Contains("DISP_CHANGE_FAILED", dm.ResolutionWarning);
    }

    [Fact]
    public void AutoResolutionOffLeavesVirtualDisplayAlone()
    {
        var fake = new FakeDisplays();
        fake.Displays.Add(Virtual(1));
        fake.Modes[@"\\.\DISPLAY1"] = new() { new(2752, 2064, 60) };
        var dm = new DisplayManager(new HostOptions { AutoResolution = false }.Normalize(), fake, NullLogger.Instance);
        dm.OnClientScreen(Screen(2064, 2752, 2752, 2064));
        Assert.Empty(fake.SetCalls);
        Assert.Contains("AutoResolution", dm.ResolutionWarning);
    }

    [Fact]
    public void DdaGrabUsesFilterComplexForOtherAdapters()
    {
        var o = new HostOptions().Normalize();
        var same = new DdaGrabSource(() => new CaptureTarget(0, 2));
        var p = same.Candidates(VideoCodec.H264).First(c => c.Id == "libx264");
        var a0 = FfmpegCommand.Build(same, p, o, probe: false);
        Assert.Contains("-f", a0);
        Assert.Contains("ddagrab=output_idx=2:framerate=60:dup_frames=0:draw_mouse=1", a0);
        Assert.Contains("-vf", a0);

        var other = new DdaGrabSource(() => new CaptureTarget(1, 0));
        var a1 = FfmpegCommand.Build(other, p, o, probe: false);
        Assert.Equal("d3d11va=dda:1", a1[a1.IndexOf("-init_hw_device") + 1]);
        Assert.Equal("dda", a1[a1.IndexOf("-filter_hw_device") + 1]);
        Assert.Equal("ddagrab=output_idx=0:framerate=60:dup_frames=0:draw_mouse=1,hwdownload,format=bgra,format=yuv420p[v]",
            a1[a1.IndexOf("-filter_complex") + 1]);
        Assert.Equal("[v]", a1[a1.IndexOf("-map") + 1]);
        Assert.DoesNotContain("-vf", a1);
        Assert.DoesNotContain("lavfi", a1);
    }

    [Fact]
    public void LegacyOutputIndexStillHonoured()
    {
        var o = new HostOptions { Display = "", OutputIndex = 2 }.Normalize();
        Assert.Equal("index:2", o.Display);
        Assert.Equal("auto", new HostOptions().Normalize().Display);
    }
}
