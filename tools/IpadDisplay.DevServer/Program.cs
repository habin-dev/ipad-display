// Cross-platform development server: same host runtime, but capturing a synthetic test pattern with
// libx264/libx265 instead of ddagrab. Used for the automated end-to-end test and for working on the web client
// without Windows.
using IpadDisplay.Core;
using IpadDisplay.Core.Capture;
using IpadDisplay.Core.Config;
using IpadDisplay.Core.Media;

string? Arg(string name) { var i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }

var paths = new AppPaths(Arg("--data") ?? Path.Combine(Path.GetTempPath(), "ipad-display-dev"));
var options = HostOptions.LoadOrCreate(paths.ConfigFile, Console.Error.WriteLine);
if (Arg("--http") is { } http) options.HttpPort = int.Parse(http);
if (Arg("--https") is { } https) options.HttpsPort = int.Parse(https);
if (Arg("--codec") is { } codec) options.Codec = codec;
if (Arg("--idle") is { } idle) options.IdleStopSeconds = int.Parse(idle);
// Virtual display auto attach/detach only when asked for (keeps the other dev/e2e scenarios deterministic).
options.ManageVirtualDisplay = Arg("--virtual-off") != null;
if (Arg("--virtual-off") is { } off) options.VirtualDisplayOffDelaySeconds = int.Parse(off);
// Device approval is off for the dev server unless --pairing is given (approve via POST /api/pairing/approve?id=).
options.RequireApproval = args.Contains("--pairing");
options.StartWithWindows = false;
options.Normalize();

var source = new TestPatternSource(Arg("--size") ?? "1280x720", int.Parse(Arg("--fps") ?? "30"), Arg("--pattern") ?? "moving", Arg("--lock-file"));
await using var rt = new HostRuntime(new HostRuntimeSettings
{
    Paths = paths,
    Options = options,
    Source = source,
    EchoLogToConsole = true,
    WwwOverrideDir = Arg("--www"),
    // --fake-displays: a primary monitor plus a "Virtual Display Driver" monitor whose mode changes are only
    // recorded, to exercise display selection and auto-resolution without Windows.
    DisplayProvider = args.Contains("--fake-displays") ? new FakeDisplayProvider() : null,
    // --input-log <file>: record injected mouse input instead of moving a real cursor.
    InputInjector = Arg("--input-log") is { } inputLog ? new RecordingInputInjector(inputLog) : null,
    PenInjector = Arg("--input-log") is { } penLog ? new RecordingInputInjector(penLog) : null,
});
await rt.StartAsync();

var done = new TaskCompletionSource();
using var sigInt = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGINT, c => { c.Cancel = true; done.TrySetResult(); });
using var sigTerm = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, c => { c.Cancel = true; done.TrySetResult(); });
await done.Task;

/// <summary>Writes every injected mouse primitive as a line ("move X Y", "button Left down", "wheel DY DX").</summary>
sealed class RecordingInputInjector(string path) : IpadDisplay.Core.Input.IInputInjector, IpadDisplay.Core.Input.IPenInjector
{
    public void Inject(IpadDisplay.Core.Input.PenPhase phase, IpadDisplay.Core.Input.PenSample s) =>
        Write($"pen {phase} {s.X} {s.Y} p{s.Pressure} t{s.TiltX},{s.TiltY}");
    private readonly object _lock = new();
    private void Write(string line) { lock (_lock) File.AppendAllText(path, line + "\n"); }
    public void MoveTo(int x, int y) => Write($"move {x} {y}");
    public void Button(IpadDisplay.Core.Input.MouseButton button, bool down) => Write($"button {button} {(down ? "down" : "up")}");
    public void Wheel(int dy, int dx) => Write($"wheel {dy} {dx}");
}

sealed class FakeDisplayProvider : IDisplayProvider
{
    private readonly object _lock = new();
    private readonly List<DisplayOutput> _displays = new()
    {
        new(@"\\.\DISPLAY1", 0, 0, "Fake GPU", "Fake GPU", "Generic PnP Monitor", 1920, 1080, 60, 0, 0, true),
        new(@"\\.\DISPLAY2", 0, 1, "Fake GPU", "Virtual Display Driver", "VDD by MTT", 1920, 1080, 60, 1920, 0, false),
    };

    private readonly Dictionary<string, DisplayOutput> _detached = new();

    public IReadOnlyList<DisplayOutput> GetDisplays() { lock (_lock) return _displays.ToList(); }

    public IReadOnlyList<string> GetDetachedVirtualDevices() { lock (_lock) return _detached.Keys.ToList(); }

    public bool TryAttach(string deviceName, DisplayMode mode, int x, int y, out string error)
    {
        lock (_lock)
        {
            error = "";
            if (!_detached.Remove(deviceName, out var d)) { error = "not detached"; return false; }
            _displays.Add(d with { Width = mode.Width, Height = mode.Height, RefreshHz = mode.RefreshHz, X = x, Y = y });
            return true;
        }
    }

    public bool TryDetach(string deviceName, out string error)
    {
        lock (_lock)
        {
            error = "";
            var i = _displays.FindIndex(d => d.DeviceName == deviceName);
            if (i < 0) { error = "not attached"; return false; }
            _detached[deviceName] = _displays[i];
            _displays.RemoveAt(i);
            return true;
        }
    }

    public IReadOnlyList<DisplayMode> GetModes(string deviceName) => deviceName.EndsWith("2")
        ? new[] { new DisplayMode(1920, 1080, 60), new DisplayMode(2048, 1536, 60), new DisplayMode(1536, 2048, 60), new DisplayMode(2752, 2064, 60), new DisplayMode(2064, 2752, 60) }
        : new[] { new DisplayMode(1920, 1080, 60) };

    public bool TrySetMode(string deviceName, DisplayMode mode, out string error)
    {
        lock (_lock)
        {
            var i = _displays.FindIndex(d => d.DeviceName == deviceName);
            _displays[i] = _displays[i] with { Width = mode.Width, Height = mode.Height, RefreshHz = mode.RefreshHz };
        }
        error = "";
        return true;
    }
}

/// <summary>
/// lavfi test pattern. "sparse" emits one changed frame every 2 s, like a mostly static desktop with dup_frames=0.
/// --lock-file simulates the Windows lock screen: while that file exists, capture fails the way ddagrab does.
/// </summary>
sealed class TestPatternSource(string size, int fps, string pattern, string? lockFile) : ICaptureSource
{
    private const string LockedMarker = "simulated-locked-desktop";

    public string Description => $"test pattern {size}@{fps} ({pattern}){(lockFile != null ? $", lock file {lockFile}" : "")}";
    public string? RequiredFilter => "testsrc2";

    public IReadOnlyList<string> InputArgs(HostOptions o, bool probe) =>
        lockFile != null && File.Exists(lockFile)
            ? new[] { "-i", Path.Combine(Path.GetTempPath(), LockedMarker, "capture") } // fails: "...simulated-locked-desktop...: No such file"
            : new[] { "-re", "-f", "lavfi", "-i", $"testsrc2=size={size}:rate={fps}" };

    public bool IsCaptureUnavailable(string ffmpegErrorOutput) => ffmpegErrorOutput.Contains(LockedMarker, StringComparison.Ordinal);

    public IReadOnlyList<EncoderProfile> Candidates(VideoCodec codec)
    {
        var sparse = pattern == "sparse" ? $"select='not(mod(n\\,{fps * 2}))'," : "";
        return codec == VideoCodec.Hevc
            ? new[] { new EncoderProfile("libx265", "libx265", codec, EncoderVendor.Software, sparse + "format=yuv420p") }
            : new[] { new EncoderProfile("libx264", "libx264", codec, EncoderVendor.Software, sparse + "format=yuv420p") };
    }
}
