using System.Security.Cryptography;
using System.Text;
using IpadDisplay.Core;
using IpadDisplay.Core.Capture;
using IpadDisplay.Core.Config;
using IpadDisplay.Core.Web;
using Microsoft.Extensions.Logging;

namespace IpadDisplay.Host;

internal static class Program
{
    private const string Usage = """
        iPad Display host

          IpadDisplay.exe                 tray app (normal use)
          IpadDisplay.exe --console       same, with the log printed to a console window
          IpadDisplay.exe --data <dir>    use another data directory (default %LOCALAPPDATA%\IpadDisplay)
          IpadDisplay.exe --self-test-input [--out <file>]
                                          check that pen (hover only, no click) can be injected
          IpadDisplay.exe --list-displays [--out <file>]
                                          print monitors as the capture sees them (and the one "auto" picks)

        Administrator only (used by the installer; log: %ProgramData%\IpadDisplay\driver.log):
          IpadDisplay.exe --install-driver [--driver-dir <dir>]
                                          install/update the virtual display with all iPad resolutions
          IpadDisplay.exe --uninstall-driver
                                          remove it again (only if the installer added it)
          IpadDisplay.exe --add-resolution <W>x<H>
                                          add one resolution and restart the virtual display
        """;

    [STAThread]
    private static int Main(string[] args)
    {
        bool console = args.Contains("--console");
        string? dataDir = null;
        for (int i = 0; i < args.Length - 1; i++) if (args[i] == "--data") dataDir = args[i + 1];
        if (args.Contains("--help") || args.Contains("-h") || args.Contains("/?"))
        {
            Native.AttachConsole(-1);
            Console.WriteLine(Usage);
            return 0;
        }
        if (DriverCommands.Handles(args)) return DriverCommands.Run(args);
        if (args.Contains("--list-displays")) return ListDisplays(args);
        if (args.Contains("--self-test-input")) return SelfTestInput(args);
        if (Array.IndexOf(args, "--screenshot-settings") is var si and >= 0 && si + 1 < args.Length) return ScreenshotSettings(args[si + 1]);
        if (Array.IndexOf(args, "--screenshot-pairing") is var pi and >= 0 && pi + 1 < args.Length) return ScreenshotPairing(args[pi + 1]);
        if (Array.IndexOf(args, "--screenshot-connect") is var ci and >= 0 && ci + 1 < args.Length) return ScreenshotConnect(args[ci + 1]);
        if (console && !Native.AttachConsole(-1)) Native.AllocConsole();
        if (console)
        {
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        }

        var paths = new AppPaths(dataDir);

        // One instance per data directory: two hosts would fight over the ports and the GPU encoder.
        var mutexName = "Local\\IpadDisplayHost-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(paths.DataDir.ToLowerInvariant())))[..16];
        using var mutex = new Mutex(true, mutexName, out var created);
        if (!created)
        {
            MessageBox.Show("iPad Display가 이미 실행 중입니다. 알림 영역(트레이)의 아이콘을 확인하세요.", "iPad Display",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 1;
        }

        ApplicationConfiguration.Initialize();

        var warnings = new List<string>();
        var options = HostOptions.LoadOrCreate(paths.ConfigFile, warnings.Add);
        ApplyInstallerChoices(options, paths.ConfigFile, warnings);
        HostRuntime? runtimeRef = null;
        var runtime = new HostRuntime(new HostRuntimeSettings
        {
            Paths = paths,
            Options = options,
            // Resolve the monitor (virtual display first) right before each capture start.
            Source = new DdaGrabSource(() => runtimeRef?.Displays.ResolveTarget() ?? new CaptureTarget(0, options.OutputIndex)),
            EchoLogToConsole = console,
            DisplayProvider = new WindowsDisplayProvider(),
            InputInjector = new WindowsInputInjector(),
            PenInjector = new WindowsPenInjector(),
        });
        runtimeRef = runtime;
        foreach (var w in warnings) runtime.Log.LogWarning("{Warning}", w);

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => runtime.Log.LogError(e.Exception, "Unhandled UI exception");
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            runtime.Log.LogCritical(e.ExceptionObject as Exception, "Unhandled exception (terminating={Terminating})", e.IsTerminating);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            runtime.Log.LogWarning(e.Exception, "Unobserved task exception");
            e.SetObserved();
        };

        FfmpegProcess.ProcessStarted = ChildProcessJob.Add;

        StartupRegistration.Apply(options.StartWithWindows, dataDir, runtime.Log);

        using (var tray = new TrayContext(runtime, quietStart: args.Contains("--autostart"), dataDirArg: dataDir))
        {
            Application.Run(tray); // TrayContext starts the runtime from inside the message loop
        }

        // Off the UI thread: the WinForms sync context is gone once the loop has ended.
        Task.Run(() => runtime.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(8));
        return 0;
    }

    /// <summary>
    /// Diagnostic: inject a pen hover at the current cursor position and take the pen out of range again
    /// (no contact, no click), plus a mouse move to where the cursor already is. Verifies the native layouts.
    /// </summary>
    private static int SelfTestInput(string[] args)
    {
        string? outFile = null;
        for (int i = 0; i < args.Length - 1; i++) if (args[i] == "--out") outFile = args[i + 1];
        var sb = new StringBuilder();
        int code = 0;
        var pos = Cursor.Position;
        try
        {
            new WindowsInputInjector().MoveTo(pos.X, pos.Y);
            sb.AppendLine($"mouse: OK (moved to current position {pos.X},{pos.Y})");
        }
        catch (Exception ex) { sb.AppendLine("mouse: FAILED " + ex.Message); code = 2; }
        using var pen = new WindowsPenInjector();
        try
        {
            pen.Inject(Core.Input.PenPhase.Hover, new Core.Input.PenSample(pos.X, pos.Y, 0, 10, -5, 0));
            pen.Inject(Core.Input.PenPhase.Hover, new Core.Input.PenSample(pos.X + 1, pos.Y, 0, 10, -5, 0));
            pen.Inject(Core.Input.PenPhase.Leave, new Core.Input.PenSample(pos.X + 1, pos.Y, 0, 0, 0, 0));
            sb.AppendLine("pen: OK (hover + leave injected)");
        }
        catch (Exception ex) { sb.AppendLine("pen: FAILED " + ex.Message); code = 3; }
        if (outFile != null) File.WriteAllText(outFile, sb.ToString());
        else
        {
            if (!Native.AttachConsole(-1)) Native.AllocConsole();
            Console.WriteLine();
            Console.Write(sb.ToString());
        }
        return code;
    }

    /// <summary>Renders the settings window to a PNG (used by CI to check the layout on a real Windows).</summary>
    private static int ScreenshotSettings(string path)
    {
        ApplicationConfiguration.Initialize();
        IReadOnlyList<DisplayOutput> Displays()
        {
            try { return new WindowsDisplayProvider().GetDisplays(); } catch { return Array.Empty<DisplayOutput>(); }
        }
        using var form = new SettingsForm(new HostOptions().Normalize(), Displays,
            () => "현재: hevc_nvenc · 60 fps · 12.3 Mbit/s · iPad 1대\n화질 20 · 상한 30 Mbit/s · 60 fps", _ => { },
            () => new[] { new Core.Security.PairedDevice { Id = "0123456789ab", Name = "iPad (192.168.0.23)", ApprovedAt = DateTime.Now.AddDays(-3), LastSeenAt = DateTime.Now } },
            _ => true);
        Render(form, path);
        return 0;
    }

    /// <summary>Renders the "new iPad" approval window to a PNG (CI layout check).</summary>
    private static int ScreenshotPairing(string path)
    {
        ApplicationConfiguration.Initialize();
        var dir = Path.Combine(Path.GetTempPath(), "ipad-display-shot-" + Environment.ProcessId);
        Directory.CreateDirectory(dir);
        var pairing = new Core.Security.DevicePairing(Path.Combine(dir, "paired.json"), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, () => true);
        var req = pairing.Begin(new string('a', 43), "192.168.0.23", out _)!;
        using var form = new PairingForm(req, _ => { }, _ => { });
        Render(form, path);
        return 0;
    }

    /// <summary>Renders the "Connect an iPad" window (QR code) to a PNG (CI layout check).</summary>
    private static int ScreenshotConnect(string path)
    {
        ApplicationConfiguration.Initialize();
        var addrs = new[]
        {
            new NetworkInfo.LocalAddress(System.Net.IPAddress.Parse("192.168.0.10"), "Wi-Fi", "Wireless80211", "Intel Wi-Fi 6E AX211", true),
            new NetworkInfo.LocalAddress(System.Net.IPAddress.Parse("172.20.48.1"), "vEthernet (WSL)", "Ethernet", "Hyper-V Virtual Ethernet Adapter"),
            new NetworkInfo.LocalAddress(System.Net.IPAddress.Parse("169.254.10.20"), "이더넷 2", "Ethernet"),
        };
        using var form = new ConnectForm(8080, addrs, () => (SetupProgress.Step.SetupPageOpened, "192.168.0.23"), () => 0, () => 0);
        Render(form, path);
        return 0;
    }

    private static void Render(Form form, string path)
    {
        form.StartPosition = FormStartPosition.Manual;
        form.Location = new System.Drawing.Point(0, 0);
        form.Show();
        for (int i = 0; i < 10; i++) { Application.DoEvents(); Thread.Sleep(30); }
        using var bmp = new System.Drawing.Bitmap(form.Width, form.Height);
        form.DrawToBitmap(bmp, new System.Drawing.Rectangle(0, 0, form.Width, form.Height));
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    /// <summary>Diagnostic: monitors as ddagrab sees them, their modes, and what "auto" would capture.</summary>
    private static int ListDisplays(string[] args)
    {
        string? outFile = null;
        for (int i = 0; i < args.Length - 1; i++) if (args[i] == "--out") outFile = args[i + 1];
        var sb = new StringBuilder();
        int code = 0;
        try
        {
            var provider = new WindowsDisplayProvider();
            var displays = provider.GetDisplays();
            sb.AppendLine($"{displays.Count} display(s):");
            foreach (var d in displays)
            {
                sb.AppendLine("  " + d.Describe());
                sb.AppendLine($"    gpu: {d.AdapterName} | driver: {d.DriverName} | monitor: {d.MonitorName} | at {d.X},{d.Y}");
                var modes = provider.GetModes(d.DeviceName);
                sb.AppendLine($"    modes ({modes.Count}): {string.Join(", ", modes.Take(20))}{(modes.Count > 20 ? ", ..." : "")}");
                // iPad Pro 13" (M4) and 11" (M4) native resolutions, both orientations.
                foreach (var (w, h, name) in new[] { (2752, 2064, "iPad Pro 13\""), (2420, 1668, "iPad Pro 11\"") })
                {
                    string Has(int mw, int mh)
                    {
                        var hz = modes.Where(m => m.Width == mw && m.Height == mh).Select(m => m.RefreshHz).OrderBy(x => x).ToList();
                        return hz.Count == 0 ? "없음" : string.Join("/", hz) + "Hz";
                    }
                    sb.AppendLine($"    {name}: 가로 {w}x{h} {Has(w, h)}, 세로 {h}x{w} {Has(h, w)}");
                }
            }
            foreach (var setting in new[] { "auto", "primary" })
            {
                var c = DisplaySelector.Choose(setting, displays);
                sb.AppendLine($"{setting} -> {c.Display?.Describe() ?? "-"} ({c.Reason}){(c.Warning != null ? " ! " + c.Warning : "")}");
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine("ERROR: " + ex);
            code = 2;
        }
        if (outFile != null)
        {
            File.WriteAllText(outFile, sb.ToString());
        }
        else
        {
            if (!Native.AttachConsole(-1)) Native.AllocConsole();
            Console.OutputEncoding = Encoding.UTF8;
            Console.WriteLine();
            Console.Write(sb.ToString());
        }
        return code;
    }

    /// <summary>
    /// The installer records the "check for new versions automatically" choice in HKLM\SOFTWARE\IpadDisplay
    /// (CheckForUpdates + CheckForUpdatesSetAt). Copy it into this user's settings once per install run.
    /// </summary>
    private static void ApplyInstallerChoices(HostOptions options, string configFile, List<string> warnings)
    {
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\IpadDisplay");
            if (k == null) return;
            bool? choice = k.GetValue("CheckForUpdates") is int v ? v != 0 : null;
            if (options.ApplyInstallerChoice(choice, k.GetValue("CheckForUpdatesSetAt") as string))
                options.Save(configFile);
        }
        catch (Exception ex)
        {
            warnings.Add("Could not read the installer's choices: " + ex.Message);
        }
    }
}
