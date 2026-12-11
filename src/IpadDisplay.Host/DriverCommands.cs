using System.ComponentModel;
using System.Diagnostics;
using IpadDisplay.Core.Capture;

namespace IpadDisplay.Host;

/// <summary>
/// Administrator-only command lines, run by the installer/uninstaller or (for one new iPad resolution) by the
/// tray app through a UAC prompt. Each appends to %ProgramData%\IpadDisplay\driver.log.
///
///   --install-driver [--driver-dir dir]   settings with all iPad sizes + install/update the virtual display
///   --uninstall-driver                    remove it again (only if our installer added it)
///   --add-resolution WxH                  add one size to vdd_settings.xml and restart the virtual display
/// </summary>
internal static class DriverCommands
{
    public const int RebootRequired = 3010;

    public static bool Handles(string[] args) =>
        args.Contains("--install-driver") || args.Contains("--uninstall-driver") || args.Contains("--add-resolution");

    public static int Run(string[] args)
    {
        using var log = OpenLog();
        log.WriteLine($"--- {DateTime.Now:yyyy-MM-dd HH:mm:ss} {string.Join(' ', args)}");
        try
        {
            if (args.Contains("--install-driver"))
            {
                var dir = Arg(args, "--driver-dir") ?? Path.Combine(AppContext.BaseDirectory, "driver");
                bool existed = VirtualDisplayDriver.IsInstalled();
                var added = VirtualDisplayDriver.EnsureSettings(dir, VddSettings.IpadModes(), log);
                var reboot = VirtualDisplayDriver.Install(dir, log);
                if (existed && added.Count > 0) VirtualDisplayDriver.Restart(log);
                return reboot ? RebootRequired : 0;
            }
            if (args.Contains("--uninstall-driver"))
            {
                VirtualDisplayDriver.Uninstall(log, force: args.Contains("--force"));
                return 0;
            }
            if (Arg(args, "--add-resolution") is { } spec)
            {
                if (!TryParseSize(spec, out var w, out var h)) throw new ArgumentException("expected WIDTHxHEIGHT, got " + spec);
                if (!VirtualDisplayDriver.IsInstalled())
                {
                    log.WriteLine("virtual display driver is not installed");
                    return 2;
                }
                var added = VirtualDisplayDriver.EnsureSettings(null, new[] { (w, h), (h, w) }, log);
                if (added.Count > 0) VirtualDisplayDriver.Restart(log);
                return 0;
            }
            return 1;
        }
        catch (Exception ex)
        {
            log.WriteLine("ERROR: " + ex);
            return 1;
        }
    }

    public static bool TryParseSize(string s, out int w, out int h)
    {
        w = h = 0;
        var parts = s.ToLowerInvariant().Split('x');
        return parts.Length == 2 && int.TryParse(parts[0], out w) && int.TryParse(parts[1], out h) &&
               w is >= 320 and <= 8192 && h is >= 320 and <= 8192;
    }

    /// <summary>
    /// From the (non-elevated) tray app: runs "--add-resolution" elevated. Returns null on success, otherwise
    /// a message for the user. Blocks until the elevated process ends, so call it off the UI thread.
    /// </summary>
    public static string? AddResolutionElevated(int width, int height)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return "실행 파일 경로를 알 수 없습니다.";
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, $"--add-resolution {width}x{height}")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            if (p == null) return "관리자 권한으로 실행하지 못했습니다.";
            if (!p.WaitForExit(60_000)) return "시간 초과";
            return p.ExitCode switch
            {
                0 => null,
                2 => "가상 모니터 드라이버가 설치되어 있지 않습니다. iPad Display 설치 프로그램을 다시 실행하세요.",
                _ => $"실패 (코드 {p.ExitCode}). 자세한 내용: {LogPath}",
            };
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return "취소됨";
        }
    }

    public static string LogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "IpadDisplay", "driver.log");

    private static StreamWriter OpenLog()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            return new StreamWriter(LogPath, append: true) { AutoFlush = true };
        }
        catch
        {
            return new StreamWriter(Stream.Null);
        }
    }

    private static string? Arg(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
