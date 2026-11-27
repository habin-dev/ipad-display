using System.Security.Cryptography;
using System.Text;
using IpadDisplay.Core;
using IpadDisplay.Core.Capture;
using IpadDisplay.Core.Config;
using Microsoft.Extensions.Logging;

namespace IpadDisplay.Host;

internal static class Program
{
    private const string Usage = """
        iPad Display host

          IpadDisplay.exe                 tray app (normal use)
          IpadDisplay.exe --console       same, with the log printed to a console window
          IpadDisplay.exe --data <dir>    use another data directory (default %LOCALAPPDATA%\IpadDisplay)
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
        var runtime = new HostRuntime(new HostRuntimeSettings
        {
            Paths = paths,
            Options = options,
            Source = new DdaGrabSource(),
            EchoLogToConsole = console,
        });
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

        using (var tray = new TrayContext(runtime))
        {
            Application.Run(tray); // TrayContext starts the runtime from inside the message loop
        }

        // Off the UI thread: the WinForms sync context is gone once the loop has ended.
        Task.Run(() => runtime.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(8));
        return 0;
    }
}
