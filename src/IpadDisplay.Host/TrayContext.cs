using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using IpadDisplay.Core;
using IpadDisplay.Core.Capture;
using IpadDisplay.Core.Diagnostics;
using Microsoft.Extensions.Logging;

namespace IpadDisplay.Host;

/// <summary>Notification-area icon and menu. (A fuller settings UI is planned for P4.)</summary>
internal sealed class TrayContext : ApplicationContext
{
    private readonly HostRuntime _rt;
    private readonly ILogger _log;
    private readonly NotifyIcon _icon;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _urlsMenu;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly Dictionary<Color, Icon> _icons = new();
    private DisplayWatcher? _watcher;
    private string _lastProblemShown = "";

    public TrayContext(HostRuntime rt)
    {
        _rt = rt;
        _log = rt.Loggers.CreateLogger("Tray");

        var menu = new ContextMenuStrip();
        _statusItem = new ToolStripMenuItem("시작 중…") { Enabled = false };
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        _urlsMenu = new ToolStripMenuItem("iPad 접속 주소 (클릭하면 복사)");
        menu.Items.Add(_urlsMenu);
        menu.Items.Add("이 PC에서 설정 페이지 열기", null, (_, _) => OpenUrl($"http://localhost:{rt.Options.HttpPort}/setup"));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("캡처 다시 시작", null, (_, _) => rt.Supervisor.RequestRestart("tray menu", reprobeEncoders: true));
        menu.Items.Add("상태 보기 (JSON)", null, (_, _) => OpenUrl($"http://localhost:{rt.Options.HttpPort}/api/status"));
        menu.Items.Add("로그 폴더 열기", null, (_, _) => OpenPath(rt.Paths.LogDir));
        menu.Items.Add("진단 정보 저장 (바탕화면에 zip)", null, (_, _) => SaveDiagnostics());
        menu.Items.Add("설정 파일 열기 (변경 후 재실행)", null, (_, _) => OpenPath(rt.Paths.ConfigFile));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("종료", null, (_, _) => ExitThread());
        menu.Opening += (_, _) => RefreshMenu();

        _icon = new NotifyIcon
        {
            Icon = IconFor(Color.Gray),
            Text = "iPad Display",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.DoubleClick += (_, _) => OpenUrl($"http://localhost:{rt.Options.HttpPort}/setup");

        _timer = new System.Windows.Forms.Timer { Interval = 1000 };
        _timer.Tick += (_, _) => RefreshIcon();
        _timer.Start();

        // Start once the message loop runs, so every continuation (timers, SystemEvents, balloons) is on the UI thread.
        var startTimer = new System.Windows.Forms.Timer { Interval = 1 };
        startTimer.Tick += (_, _) =>
        {
            startTimer.Stop();
            startTimer.Dispose();
            Start();
        };
        startTimer.Start();
    }

    /// <summary>Starts the runtime; on fatal startup errors shows a message and exits.</summary>
    private async void Start()
    {
        try
        {
            await _rt.StartAsync();
            _watcher = new DisplayWatcher(_rt);
            var first = _rt.SetupUrls().FirstOrDefault() ?? $"http://<PC IP>:{_rt.Options.HttpPort}/setup";
            _icon.ShowBalloonTip(5000, "iPad Display 실행 중", $"iPad Safari에서 {first} 를 여세요.", ToolTipIcon.Info);
        }
        catch (Exception ex)
        {
            _log.LogCritical(ex, "Startup failed");
            MessageBox.Show($"iPad Display를 시작할 수 없습니다.\n\n{ex.Message}\n\n로그: {_rt.Paths.LogDir}", "iPad Display",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            ExitThread();
        }
    }

    private void RefreshIcon()
    {
        var s = _rt.Supervisor;
        var clients = _rt.Hub.ClientCount;
        Color color;
        string text;
        if (_rt.FfmpegProblem != null)
        {
            color = Color.Firebrick;
            text = "ffmpeg 문제";
            if (_lastProblemShown != _rt.FfmpegProblem)
            {
                _lastProblemShown = _rt.FfmpegProblem;
                _icon.ShowBalloonTip(10000, "iPad Display: ffmpeg 문제", _rt.FfmpegProblem, ToolTipIcon.Error);
            }
        }
        else
        {
            (color, text) = s.State switch
            {
                PipelineState.Streaming => (Color.LimeGreen, $"전송 중 · {clients}대"),
                PipelineState.Starting or PipelineState.Probing => (Color.Gold, "캡처 시작 중"),
                PipelineState.Backoff or PipelineState.Error => (Color.OrangeRed, "복구 중"),
                PipelineState.CaptureBlocked => (Color.SlateGray, "캡처 대기 (잠금 화면 등)"),
                _ => (Color.SteelBlue, clients > 0 ? $"대기 · {clients}대" : "대기 중 (iPad 미연결)"),
            };
        }
        _icon.Icon = IconFor(color);
        var tip = $"iPad Display — {text}";
        _icon.Text = tip.Length > 63 ? tip[..63] : tip;
    }

    private void RefreshMenu()
    {
        var s = _rt.Supervisor;
        var (fps, bps) = _rt.Hub.Rates();
        var line = _rt.FfmpegProblem ?? s.State switch
        {
            PipelineState.Streaming => $"전송 중: {s.CurrentProfile?.Id} · {fps:0} fps · {bps / 1e6:0.0} Mbit/s · iPad {_rt.Hub.ClientCount}대",
            PipelineState.Idle => "대기 중: iPad 연결을 기다립니다",
            _ => $"{s.State}: {s.StateDetail}",
        };
        if (s.LastError != null && s.State != PipelineState.Streaming) line += $"  (최근 오류: {Truncate(s.LastError, 80)})";
        _statusItem.Text = line;

        _urlsMenu.DropDownItems.Clear();
        foreach (var u in _rt.SetupUrls().Concat(_rt.AccessUrls()))
        {
            var url = u;
            _urlsMenu.DropDownItems.Add(url, null, (_, _) =>
            {
                try { Clipboard.SetText(url); } catch { }
            });
        }
    }

    private void SaveDiagnostics()
    {
        try
        {
            var extra = new Dictionary<string, string>
            {
                ["displays"] = DisplayWatcher.Signature(),
                ["windows"] = $"{Environment.OSVersion.VersionString}",
            };
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var zip = DiagnosticsBundle.Create(_rt, string.IsNullOrEmpty(desktop) ? _rt.Paths.DataDir : desktop, extra);
            _log.LogInformation("Diagnostics saved to {Zip}", zip);
            Process.Start("explorer.exe", $"/select,\"{zip}\"");
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Saving diagnostics failed");
            MessageBox.Show("진단 정보 저장 실패: " + ex.Message, "iPad Display");
        }
    }

    private Icon IconFor(Color c)
    {
        if (_icons.TryGetValue(c, out var existing)) return existing;
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var frame = new Pen(Color.White, 3);
            using var fill = new SolidBrush(c);
            g.FillRectangle(fill, 5, 7, 22, 16);
            g.DrawRectangle(frame, 4, 6, 24, 18);
            g.FillRectangle(Brushes.White, 13, 26, 6, 3);
        }
        var h = bmp.GetHicon();
        var icon = (Icon)Icon.FromHandle(h).Clone();
        Native.DestroyIcon(h);
        _icons[c] = icon;
        return icon;
    }

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "…";

    private void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { _log.LogWarning("Could not open {Url}: {Message}", url, ex.Message); }
    }

    private void OpenPath(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { _log.LogWarning("Could not open {Path}: {Message}", path, ex.Message); }
    }

    protected override void ExitThreadCore()
    {
        _timer.Stop();
        _watcher?.Dispose();
        _icon.Visible = false;
        _icon.Dispose();
        foreach (var i in _icons.Values) i.Dispose();
        base.ExitThreadCore();
    }
}
