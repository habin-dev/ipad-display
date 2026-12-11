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
    public Dictionary<string, DisplayOutput> Detached { get; } = new();
    public List<string> AttachLog { get; } = new();

    public IReadOnlyList<string> GetDetachedVirtualDevices() => Detached.Keys.ToList();

    public bool TryAttach(string deviceName, DisplayMode mode, int x, int y, out string error)
    {
        error = "";
        if (!Detached.Remove(deviceName, out var d)) { error = "not detached"; return false; }
        Displays.Add(d with { Width = mode.Width, Height = mode.Height, RefreshHz = mode.RefreshHz, X = x, Y = y });
        AttachLog.Add($"attach {deviceName} {mode} at {x},{y}");
        return true;
    }

    public bool TryDetach(string deviceName, out string error)
    {
        error = "";
        var i = Displays.FindIndex(d => d.DeviceName == deviceName);
        if (i < 0) { error = "not attached"; return false; }
        Detached[deviceName] = Displays[i];
        Displays.RemoveAt(i);
        AttachLog.Add($"detach {deviceName}");
        return true;
    }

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

        var missing = new List<(int, int)>();
        dm.ResolutionMissing += (w, h) => missing.Add((w, h));
        fake.Displays.Add(Virtual(2));
        fake.Modes[@"\\.\DISPLAY2"] = new() { new(1920, 1080, 60) };
        dm.OnClientScreen(Screen(2064, 2752, 2752, 2064));
        dm.OnClientScreen(Screen(2064, 2752, 2752, 2064));
        Assert.Empty(fake.SetCalls);
        Assert.Contains("해상도 추가", dm.ResolutionWarning);
        Assert.Equal(new[] { (2752, 2064) }, missing); // offered once per size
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

public class VirtualDisplayPowerTests
{
    private static DisplayOutput Primary() =>
        new(@"\\.\DISPLAY1", 0, 0, "GPU", "NVIDIA GeForce RTX 4060", "Generic PnP Monitor", 1920, 1080, 180, 0, 0, true);

    private static DisplayOutput Vdd() =>
        new(@"\\.\DISPLAY5", 0, 2, "GPU", "Virtual Display Driver", "Generic PnP Monitor", 800, 600, 30, 0, 0, false);

    private static JsonElement Screen() =>
        JsonDocument.Parse("{\"w\":2064,\"h\":2752,\"vw\":2752,\"vh\":2000,\"cw\":2752,\"ch\":1936}").RootElement.Clone();

    private static FakeDisplays DetachedVdd()
    {
        var fake = new FakeDisplays();
        fake.Displays.Add(Primary());
        fake.Detached[@"\\.\DISPLAY5"] = Vdd();
        fake.Modes[@"\\.\DISPLAY5"] = new() { new(2752, 1936, 60), new(2752, 1936, 120), new(2064, 2624, 60), new(800, 600, 30) };
        return fake;
    }

    [Fact]
    public void AttachesOnlyWhileWantedInIpadResolutionAndDetachesOnRequest()
    {
        var fake = DetachedVdd();
        bool wanted = false;
        var dm = new DisplayManager(new HostOptions().Normalize(), fake, NullLogger.Instance, () => wanted);

        dm.ResolveTarget();                       // no iPad: stays detached, mirrors the primary
        Assert.Empty(fake.AttachLog);
        Assert.Equal(@"\\.\DISPLAY1", dm.LastChoice!.Display!.DeviceName);

        wanted = true;                            // iPad connects and says hello
        dm.OnClientScreen(Screen());
        Assert.Equal(@"attach \\.\DISPLAY5 2752x1936@60Hz at -2752,0", fake.AttachLog.Single()); // left of the primary
        Assert.Equal(new CaptureTarget(0, 2), dm.ResolveTarget());
        Assert.True(dm.VirtualAttached);

        dm.DetachVirtual("test");
        Assert.Equal(@"detach \\.\DISPLAY5", fake.AttachLog[^1]);
        Assert.False(dm.VirtualAttached);
        Assert.Single(fake.Displays);             // the real monitor is untouched
    }

    [Fact]
    public void RemembersWhereTheUserPutItAcrossRestarts()
    {
        var state = Path.Combine(Directory.CreateTempSubdirectory().FullName, "virtual-display.json");
        var fake = DetachedVdd();
        var dm = new DisplayManager(new HostOptions().Normalize(), fake, NullLogger.Instance, () => true, state);
        dm.OnClientScreen(Screen());
        // The user drags the iPad display to sit left and a bit above the main monitor.
        var i = fake.Displays.FindIndex(d => d.DeviceName == @"\\.\DISPLAY5");
        fake.Displays[i] = fake.Displays[i] with { X = -2752, Y = -383 };
        dm.DetachVirtual("iPad gone");

        var dm2 = new DisplayManager(new HostOptions().Normalize(), fake, NullLogger.Instance, () => true, state); // host restarted
        dm2.ResolveTarget();
        Assert.Equal(@"attach \\.\DISPLAY5 2752x1936@60Hz at -2752,-383", fake.AttachLog[^1]);
    }

    [Fact]
    public void LeavesThingsAloneWhenNotManagedOrMirroringOnPurpose()
    {
        var fake = DetachedVdd();
        new DisplayManager(new HostOptions { ManageVirtualDisplay = false }.Normalize(), fake, NullLogger.Instance, () => true).OnClientScreen(Screen());
        new DisplayManager(new HostOptions { Display = "primary" }.Normalize(), fake, NullLogger.Instance, () => true).OnClientScreen(Screen());
        Assert.Empty(fake.AttachLog);

        fake.Detached.Clear();
        fake.Displays.Add(Vdd());
        new DisplayManager(new HostOptions { ManageVirtualDisplay = false }.Normalize(), fake, NullLogger.Instance).DetachVirtual("x");
        Assert.Equal(2, fake.Displays.Count);
    }
}

public class P4Tests
{
    [Fact]
    public void QualityPresetsDriveEncoderArgs()
    {
        var o = new HostOptions().Normalize();
        Assert.Equal(("balanced", 20, 30), (o.QualityPreset, o.EffectiveQuality, o.EffectiveBitrateMbps)); // same as before presets
        o.QualityPreset = "sharp";
        Assert.Equal((17, 60), (o.EffectiveQuality, o.EffectiveBitrateMbps));
        o.QualityPreset = "custom"; o.Quality = 23; o.BitrateMbps = 44;
        Assert.Equal((23, 44), (o.EffectiveQuality, o.EffectiveBitrateMbps));
        Assert.Equal("balanced", new HostOptions { QualityPreset = "ULTRA" }.Normalize().QualityPreset);

        var src = new DdaGrabSource();
        var p = src.Candidates(VideoCodec.H264)[0]; // h264_nvenc
        var args = FfmpegCommand.Build(src, p, new HostOptions { QualityPreset = "saver" }.Normalize(), false);
        Assert.Equal("25", args[args.IndexOf("-cq") + 1]);
        Assert.Equal("12M", args[args.IndexOf("-maxrate") + 1]);
    }

    [Fact]
    public void FrameRateChangeRefitsVirtualDisplayTo120Hz()
    {
        var fake = new FakeDisplays();
        fake.Displays.Add(new DisplayOutput(@"\\.\DISPLAY5", 0, 2, "GPU", "Virtual Display Driver", "Generic PnP Monitor", 2752, 1936, 60, -2752, 0, false));
        fake.Modes[@"\\.\DISPLAY5"] = new() { new(2752, 1936, 60), new(2752, 1936, 120), new(2752, 1936, 144) };
        var o = new HostOptions().Normalize();
        var dm = new DisplayManager(o, fake, NullLogger.Instance);
        dm.OnClientScreen(JsonDocument.Parse("{\"w\":2064,\"h\":2752,\"vw\":2752,\"vh\":2000,\"cw\":2752,\"ch\":1936}").RootElement.Clone());
        Assert.Empty(fake.SetCalls); // already 2752x1936@60 for 60 fps

        o.FrameRate = 120;
        dm.Refit();
        Assert.Equal(new DisplayMode(2752, 1936, 120), fake.SetCalls.Single().Mode);

        dm.Refit();
        Assert.Single(fake.SetCalls); // stable once it matches
    }
}
