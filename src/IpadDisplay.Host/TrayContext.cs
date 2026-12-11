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
    private readonly ToolStripMenuItem _displayMenu;
    private readonly ToolStripMenuItem _inputItem;
    private string? _lastResolutionWarningShown;
    private readonly ToolStripMenuItem _addResolutionItem;
    private readonly ToolStripMenuItem _updateItem;
    private readonly UpdateChecker _updates;
    private System.Windows.Forms.Timer? _updateTimer;
    private string? _updateBalloonShownFor;
    private bool _balloonIsUpdate;
    private bool _offeringResolution;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly Dictionary<Color, Icon> _icons = new();
    private DisplayWatcher? _watcher;
    private string _lastProblemShown = "";

    private readonly Dictionary<string, PairingForm> _pairingForms = new();
    private SynchronizationContext? _ui;
    private readonly bool _quietStart;
    private readonly string? _dataDirArg;

    public TrayContext(HostRuntime rt, bool quietStart = false, string? dataDirArg = null)
    {
        _quietStart = quietStart;
        _dataDirArg = dataDirArg;
        _rt = rt;
        _log = rt.Loggers.CreateLogger("Tray");

        var menu = new ContextMenuStrip();
        _statusItem = new ToolStripMenuItem("시작 중…") { Enabled = false };
        menu.Items.Add(_statusItem);
        _updateItem = new ToolStripMenuItem("", null, (_, _) => OpenUpdate()) { Visible = false, Font = new Font(menu.Font, FontStyle.Bold) };
        menu.Items.Add(_updateItem);
        menu.Items.Add(new ToolStripSeparator());
        var settingsItem = new ToolStripMenuItem("설정…", null, (_, _) => ShowSettings()) { Font = new Font(menu.Font, FontStyle.Bold) };
        menu.Items.Add(settingsItem);
        menu.Items.Add("iPad 연결하기…", null, (_, _) => ShowConnect());
        _urlsMenu = new ToolStripMenuItem("iPad 접속 주소 (클릭하면 복사)");
        menu.Items.Add(_urlsMenu);
        _displayMenu = new ToolStripMenuItem("캡처할 모니터");
        menu.Items.Add(_displayMenu);
        _addResolutionItem = new ToolStripMenuItem("iPad 해상도를 가상 모니터에 추가…", null, (_, _) =>
        {
            if (_rt.Displays.ClientResolution is { } r) OfferResolution(r.Width, r.Height, asked: true);
        }) { Visible = false };
        menu.Items.Add(_addResolutionItem);
        _inputItem = new ToolStripMenuItem("iPad 터치로 PC 조작") { CheckOnClick = true, Checked = rt.Options.AllowInput };
        _inputItem.Click += (_, _) =>
        {
            rt.Options.AllowInput = _inputItem.Checked;
            _log.LogInformation("AllowInput set to {Value} from tray", rt.Options.AllowInput);
            SaveOptions();
        };
        menu.Items.Add(_inputItem);
        menu.Items.Add("이 PC에서 설정 페이지 열기", null, (_, _) => OpenUrl($"http://localhost:{rt.Options.HttpPort}/setup"));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("캡처 다시 시작", null, (_, _) => rt.Supervisor.RequestRestart("tray menu", reprobeEncoders: true));
        menu.Items.Add("상태 보기 (JSON)", null, (_, _) => OpenUrl($"http://localhost:{rt.Options.HttpPort}/api/status"));
        menu.Items.Add("로그 폴더 열기", null, (_, _) => OpenPath(rt.Paths.LogDir));
        menu.Items.Add("진단 정보 저장 (바탕화면에 zip)", null, (_, _) => SaveDiagnostics());
        menu.Items.Add("설정 파일 직접 열기 (고급, 변경 후 재실행)", null, (_, _) => OpenPath(rt.Paths.ConfigFile));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("새 버전 확인", null, (_, _) => CheckForUpdate(manual: true));
        menu.Items.Add($"iPad Display 정보 (버전 {ShortVersion})", null, (_, _) => ShowAbout());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("종료", null, (_, _) => ExitThread());
        menu.Opening += (_, _) =>
        {
            _addResolutionItem.Visible = _rt.Displays.ResolutionWarning?.Contains("모드가 없습니다") == true;
            RefreshMenu();
        };

        _icon = new NotifyIcon
        {
            Icon = IconFor(Color.Gray),
            Text = "iPad Display",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.DoubleClick += (_, _) => ShowSettings();
        _icon.BalloonTipClicked += (_, _) => { if (_balloonIsUpdate) OpenUpdate(); };
        _updates = new UpdateChecker(rt.Loggers.CreateLogger("Update"));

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
            _ui = SynchronizationContext.Current;
            _rt.Pairing.RequestStarted += r => _ui?.Post(_ => ShowPairing(r), null);
            _rt.Pairing.RequestEnded += (r, _) => _ui?.Post(_ => ClosePairing(r.DeviceId), null);
            _rt.Displays.ResolutionMissing += (w, h) => _ui?.Post(_ => OfferResolution(w, h, asked: false), null);
            await _rt.StartAsync();
            _watcher = new DisplayWatcher(_rt);
            // New releases: a minute after start (do not slow the start), then once a day.
            _updateTimer = new System.Windows.Forms.Timer { Interval = 60_000 };
            _updateTimer.Tick += (_, _) =>
            {
                _updateTimer.Interval = 24 * 60 * 60 * 1000;
                CheckForUpdate(manual: false);
            };
            _updateTimer.Start();
            // Auto-started at sign-in: stay silent; the iPad app turns the monitor on when opened.
            // First run (no iPad allowed yet): open the QR window so setup starts right away.
            if (!_quietStart && _rt.Pairing.Devices.Count == 0 && _rt.Options.RequireApproval) ShowConnect();
            else if (!_quietStart)
                Balloon(5000, "iPad Display 실행 중", "iPad에서 iPad Display 앱을 열면 보조 모니터가 켜집니다.", ToolTipIcon.Info);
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
                Balloon(10000, "iPad Display: ffmpeg 문제", _rt.FfmpegProblem, ToolTipIcon.Error);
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
        var rw = _rt.Displays.ResolutionWarning;
        if (rw != null && rw != _lastResolutionWarningShown && clients > 0)
            Balloon(8000, "iPad Display: 해상도", rw, ToolTipIcon.Warning);
        _lastResolutionWarningShown = rw;
        _icon.Icon = IconFor(color);
        var tip = $"iPad Display — {text}";
        _icon.Text = tip.Length > 63 ? tip[..63] : tip;
    }

    private SettingsForm? _settings;

    /// <summary>Opens (or brings to front) the settings window.</summary>
    private void ShowSettings()
    {
        if (_settings is { IsDisposed: false })
        {
            _settings.Activate();
            return;
        }
        _settings = new SettingsForm(_rt.Options, () => _rt.Displays.Refresh(), StatusLine, OnSettingsApplied,
            () => _rt.Pairing.Devices, id => _rt.Pairing.Revoke(id));
        _settings.FormClosed += (_, _) => _settings = null;
        _settings.Show();
        _settings.Activate();
    }

    private void OnSettingsApplied(SettingsApplied a)
    {
        _log.LogInformation("Settings applied: {Json}", _rt.Options.ToJson().Replace("\r", "").Replace("\n", " ").Replace("  ", ""));
        SaveOptions();
        if (a.StartupChanged) StartupRegistration.Apply(_rt.Options.StartWithWindows, _dataDirArg, _log);
        if (a.FrameRateChanged) Task.Run(() => _rt.Displays.Refit()); // e.g. switch the virtual display to 120 Hz
        if (a.CaptureChanged) _rt.Supervisor.RequestRestart("settings changed");
        _inputItem.Checked = _rt.Options.AllowInput;
    }

    /// <summary>One-line state for the settings window.</summary>
    private string StatusLine()
    {
        var s = _rt.Supervisor;
        var (fps, bps) = _rt.Hub.Rates();
        var o = _rt.Options;
        var line = s.State == PipelineState.Streaming
            ? $"현재: {s.CurrentProfile?.Id} · {fps:0} fps · {bps / 1e6:0.0} Mbit/s · iPad {_rt.Hub.ClientCount}대"
            : "현재: " + s.State switch
            {
                PipelineState.Idle => "대기 중 (iPad 앱을 열면 켜집니다)",
                PipelineState.Starting or PipelineState.Probing => "캡처 시작 중",
                PipelineState.Backoff or PipelineState.Error => "복구 중",
                PipelineState.CaptureBlocked => "캡처 대기 (잠금 화면 등)",
                PipelineState.NoFfmpeg => "ffmpeg를 찾을 수 없음",
                _ => s.State.ToString(),
            };
        line += $"\n화질 {o.EffectiveQuality} · 상한 {o.EffectiveBitrateMbps} Mbit/s · {o.FrameRate} fps";
        if (_rt.RefreshWarning() is { } rw) line += "\n⚠ " + rw;
        if (_rt.Displays.ResolutionWarning is { } dw) line += "\n⚠ " + dw;
        return line;
    }

    private void RefreshMenu()
    {
        _inputItem.Checked = _rt.Options.AllowInput;
        var s = _rt.Supervisor;
        var (fps, bps) = _rt.Hub.Rates();
        var line = _rt.FfmpegProblem ?? s.State switch
        {
            PipelineState.Streaming => $"전송 중: {s.CurrentProfile?.Id} · {fps:0} fps · {bps / 1e6:0.0} Mbit/s · iPad {_rt.Hub.ClientCount}대",
            PipelineState.Idle => "대기 중: iPad 앱을 열면 켜집니다",
            _ => $"{s.State}: {s.StateDetail}",
        };
        if (s.LastError != null && s.State != PipelineState.Streaming) line += $"  (최근 오류: {Truncate(s.LastError, 80)})";
        if (_rt.Displays.ResolutionWarning is { } warn) line += $"  ⚠ {Truncate(warn, 90)}";
        if (_rt.RefreshWarning() is { } rwarn) line += $"  ⚠ {Truncate(rwarn, 60)}";
        if (_rt.Options.ManageVirtualDisplay && _rt.Displays.VirtualAttached is { } va) line += va ? "  · 가상 모니터 켜짐" : "  · 가상 모니터 꺼짐";
        _statusItem.Text = line;
        RefreshDisplayMenu();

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

    private void RefreshDisplayMenu()
    {
        _displayMenu.DropDownItems.Clear();
        var current = _rt.Options.Display;
        var displays = _rt.Displays.Refresh();
        var selected = _rt.Displays.LastChoice?.Display?.Describe();
        _displayMenu.Text = "캡처할 모니터" + (selected != null ? $": {selected.Split(' ')[0]}" : "");

        void Add(string text, string value)
        {
            var item = new ToolStripMenuItem(text) { Checked = string.Equals(current, value, StringComparison.OrdinalIgnoreCase) };
            item.Click += (_, _) => SelectDisplay(value);
            _displayMenu.DropDownItems.Add(item);
        }
        Add("자동 (가상 디스플레이 우선, 없으면 주 모니터)", "auto");
        Add("주 모니터", "primary");
        if (displays.Count > 0) _displayMenu.DropDownItems.Add(new ToolStripSeparator());
        foreach (var d in displays)
        {
            var label = $"{d.ShortName}  {d.Width}x{d.Height}@{d.RefreshHz}Hz" +
                        (d.Primary ? "  주 모니터" : "") + (d.IsVirtual ? "  가상" : "") +
                        $"  — {(string.IsNullOrEmpty(d.MonitorName) ? d.DriverName : d.MonitorName)}";
            Add(label, d.ShortName);
        }
        _displayMenu.DropDownItems.Add(new ToolStripSeparator());
        var autoRes = new ToolStripMenuItem("가상 디스플레이 해상도를 iPad에 자동 맞춤") { Checked = _rt.Options.AutoResolution };
        autoRes.Click += (_, _) =>
        {
            _rt.Options.AutoResolution = !_rt.Options.AutoResolution;
            SaveOptions();
        };
        _displayMenu.DropDownItems.Add(autoRes);
    }

    private void SelectDisplay(string value)
    {
        if (string.Equals(_rt.Options.Display, value, StringComparison.OrdinalIgnoreCase)) return;
        _log.LogInformation("Capture display changed in tray: {Old} -> {New}", _rt.Options.Display, value);
        _rt.Options.Display = value;
        SaveOptions();
        _rt.Supervisor.RequestRestart("capture display changed to " + value);
    }

    private void SaveOptions()
    {
        try { _rt.Options.Save(_rt.Paths.ConfigFile); }
        catch (Exception ex) { _log.LogWarning(ex, "Could not save config.json"); }
    }

    private void SaveDiagnostics()
    {
        try
        {
            var extra = new Dictionary<string, string>
            {
                ["displays"] = DisplayWatcher.Signature(),
                ["capture displays (dxgi)"] = string.Join("\n", _rt.Displays.Refresh().Select(d =>
                    $"{d.Describe()} | gpu {d.AdapterName} | driver {d.DriverName} | monitor {d.MonitorName}")),
                ["capture target"] = $"{_rt.Displays.LastChoice?.Display?.Describe() ?? "-"} ({_rt.Displays.LastChoice?.Reason})",
                ["resolution"] = _rt.Displays.ResolutionWarning ?? "ok",
                ["windows"] = $"{Environment.OSVersion.VersionString}",
                ["graphics adapters"] = VirtualDisplayDriver.GraphicsAdapters(),
                ["virtual display driver"] = VirtualDisplayDriver.Describe(),
            };
            var files = VirtualDisplayDriver.DiagnosticFiles().GroupBy(f => f.Name).ToDictionary(g => g.Key, g => g.First().Path);
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var zip = DiagnosticsBundle.Create(_rt, string.IsNullOrEmpty(desktop) ? _rt.Paths.DataDir : desktop, extra, files);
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

    private ConnectForm? _connect;

    /// <summary>D3: QR code for the iPad's setup page and live progress.</summary>
    /// <summary>
    /// The virtual display has no mode for this iPad: offer to add it to the driver's settings. That needs
    /// administrator rights (one UAC prompt); the virtual display then restarts with the new resolution.
    /// </summary>
    private void OfferResolution(int width, int height, bool asked)
    {
        if (_offeringResolution) return;
        if (!VirtualDisplayDriver.IsInstalled())
        {
            if (asked)
                MessageBox.Show("이 PC의 가상 모니터는 iPad Display가 설치한 드라이버가 아니라서 자동으로 추가할 수 없습니다.\n" +
                    $"사용 중인 가상 모니터 프로그램의 설정에 {width}x{height} 해상도를 추가하세요.", "iPad Display",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        _offeringResolution = true;
        try
        {
            var answer = MessageBox.Show(
                $"연결된 iPad의 화면 크기({width}x{height})가 가상 모니터에 아직 없습니다.\n\n" +
                "지금 추가할까요? Windows의 관리자 확인 창이 한 번 뜨고, 가상 모니터가 잠깐 꺼졌다 켜집니다.\n" +
                "(iPad마다 처음 한 번만 필요합니다.)",
                "iPad Display: iPad 해상도 추가", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button1);
            if (answer != DialogResult.Yes)
            {
                _offeringResolution = false;
                return;
            }
        }
        catch
        {
            _offeringResolution = false;
            throw;
        }
        Task.Run(() =>
        {
            var error = DriverCommands.AddResolutionElevated(width, height);
            _ui?.Post(_ =>
            {
                _offeringResolution = false;
                if (error == null)
                {
                    _log.LogInformation("Added {W}x{H} to the virtual display", width, height);
                    Balloon(5000, "iPad Display", $"{width}x{height} 해상도를 추가했습니다.", ToolTipIcon.Info);
                    Task.Run(async () =>
                    {
                        await Task.Delay(3000); // the driver restarts and re-reports its modes
                        _rt.Displays.Refit();
                    });
                }
                else if (error != "취소됨")
                {
                    _log.LogWarning("Adding {W}x{H} failed: {Error}", width, height, error);
                    MessageBox.Show($"해상도를 추가하지 못했습니다.\n\n{error}", "iPad Display", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }, null);
        });
    }

    private static string ShortVersion => UpdateChecker.TryParse(HostRuntime.Version, out var v) ? v.ToString(3) : HostRuntime.Version;

    private async void CheckForUpdate(bool manual)
    {
        if (!manual && !_rt.Options.CheckForUpdates) return;
        var found = await _updates.CheckAsync(HostRuntime.Version, CancellationToken.None);
        if (found != null)
        {
            _updateItem.Text = $"새 버전 {found.Version} 받기…";
            _updateItem.Visible = true;
            if (manual || _updateBalloonShownFor != found.Version)
            {
                _updateBalloonShownFor = found.Version;
                _balloonIsUpdate = true;
                _icon.ShowBalloonTip(10000, $"iPad Display {found.Version}이(가) 나왔습니다",
                    "여기를 누르면 다운로드 페이지가 열립니다. 받은 설치 파일을 실행하면 설정은 그대로 두고 업데이트됩니다.", ToolTipIcon.Info);
            }
        }
        else if (manual)
        {
            var msg = _updates.LastChecked == null
                ? "새 버전을 확인하지 못했습니다 (인터넷 연결 또는 GitHub 접속 문제)."
                : $"최신 버전입니다 (현재 {ShortVersion}).";
            MessageBox.Show(msg, "iPad Display", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    /// <summary>Any balloon except the update offer (clicking it must not open the download page).</summary>
    private void Balloon(int ms, string title, string text, ToolTipIcon icon)
    {
        _balloonIsUpdate = false;
        _icon.ShowBalloonTip(ms, title, text, icon);
    }

    private void OpenUpdate()
    {
        if (_updates.Available is { } u) OpenUrl(u.PageUrl);
    }

    private void ShowAbout()
    {
        var notices = Path.Combine(AppContext.BaseDirectory, "licenses", "THIRD-PARTY-NOTICES.txt");
        var text = $"iPad Display {HostRuntime.Version}\n\n" +
                   "iPad를 Windows PC의 보조 모니터로 쓰는 무료 오픈소스 프로그램입니다 (MIT 라이선스).\n" +
                   $"https://github.com/{UpdateChecker.Repository}\n\n" +
                   "함께 배포하는 프로그램: FFmpeg (LGPL), Virtual Display Driver (MIT), QRCoder (MIT), .NET (MIT).\n" +
                   (File.Exists(notices) ? $"라이선스와 고지: {notices}\n\n" : "\n") +
                   "프로젝트 페이지를 열까요?";
        if (MessageBox.Show(text, "iPad Display 정보", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
            OpenUrl($"https://github.com/{UpdateChecker.Repository}");
    }

    private void ShowConnect()
    {
        if (_connect is { IsDisposed: false }) { _connect.Activate(); return; }
        _connect = new ConnectForm(_rt.Options.HttpPort, Core.Web.NetworkInfo.LocalIPv4(), () => _rt.Setup.Latest,
            () => _rt.Pairing.Devices.Count, () => _rt.Hub.ClientCount);
        _connect.FormClosed += (_, _) => _connect = null;
        _connect.Show();
        _connect.Activate();
    }

    /// <summary>D1: an unknown iPad asks to connect. Shows the code to compare with the iPad's screen.</summary>
    private void ShowPairing(Core.Security.PairingRequest r)
    {
        if (_pairingForms.ContainsKey(r.DeviceId)) return;
        var form = new PairingForm(r, id => _rt.Pairing.Approve(id), id => _rt.Pairing.Deny(id));
        form.FormClosed += (_, _) => _pairingForms.Remove(r.DeviceId);
        _pairingForms[r.DeviceId] = form;
        form.Show();
        Balloon(5000, "새 iPad 연결 요청", $"코드 {r.DisplayCode} — 화면의 창에서 허용하거나 거부하세요.", ToolTipIcon.Info);
    }

    private void ClosePairing(string deviceId)
    {
        if (!_pairingForms.TryGetValue(deviceId, out var form)) return;
        form.Decided = true;
        form.Close();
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
