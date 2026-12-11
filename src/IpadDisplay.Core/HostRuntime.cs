using System.Net.NetworkInformation;
using System.Reflection;
using IpadDisplay.Core.Capture;
using IpadDisplay.Core.Certificates;
using IpadDisplay.Core.Config;
using IpadDisplay.Core.Logging;
using IpadDisplay.Core.Streaming;
using IpadDisplay.Core.Web;
using Microsoft.Extensions.Logging;

namespace IpadDisplay.Core;

public sealed class HostRuntimeSettings
{
    public required AppPaths Paths { get; init; }
    public required HostOptions Options { get; init; }
    public required ICaptureSource Source { get; init; }
    public bool EchoLogToConsole { get; init; }
    public string? WwwOverrideDir { get; init; }

    /// <summary>Windows display enumeration / mode switching (null on other platforms).</summary>
    public IDisplayProvider? DisplayProvider { get; init; }

    /// <summary>Mouse injection for iPad touch input (SendInput on Windows; null = input ignored).</summary>
    public Input.IInputInjector? InputInjector { get; init; }

    /// <summary>Windows Ink pen injection for the Apple Pencil (null = pencil acts as a mouse).</summary>
    public Input.IPenInjector? PenInjector { get; init; }
}

/// <summary>
/// Composition root shared by the Windows tray host and the cross-platform dev server:
/// logging, certificates, web server, stream hub and the ffmpeg supervisor.
/// </summary>
public sealed class HostRuntime : IAsyncDisposable
{
    private readonly HostRuntimeSettings _settings;
    private readonly CancellationTokenSource _cts = new();
    private Task? _supervisorTask;
    private WebServer? _web;
    private Timer? _certDebounce;
    private Timer? _inputWatchdog;
    private Timer? _virtualOffTimer;
    private readonly object _virtualOffLock = new();

    /// <summary>
    /// The virtual display follows the iPad: attached when one connects (done lazily by DisplayManager before
    /// capture starts), detached after VirtualDisplayOffDelaySeconds without any iPad.
    /// </summary>
    private void OnClientsChangedForVirtualDisplay()
    {
        if (!Options.ManageVirtualDisplay || !Displays.Available) return;
        lock (_virtualOffLock)
        {
            _virtualOffTimer?.Dispose();
            _virtualOffTimer = null;
            if (Hub.ClientCount > 0) return;
            var delay = TimeSpan.FromSeconds(Options.VirtualDisplayOffDelaySeconds);
            Log.LogInformation("No iPad connected; virtual display will be detached in {Sec} s unless one reconnects", (int)delay.TotalSeconds);
            _virtualOffTimer = new Timer(_ =>
            {
                if (Hub.ClientCount > 0) return;
                try { Displays.DetachVirtual($"no iPad for {(int)delay.TotalSeconds} s"); }
                catch (Exception ex) { Log.LogWarning(ex, "Detaching the virtual display failed"); }
            }, null, delay, Timeout.InfiniteTimeSpan);
        }
    }

    public HostRuntime(HostRuntimeSettings settings)
    {
        _settings = settings;
        var level = Enum.TryParse<LogLevel>(settings.Options.LogLevel, true, out var l) ? l : LogLevel.Information;
        FileLogger = new FileLoggerProvider(settings.Paths.LogDir, level, settings.Options.LogRetentionDays, settings.EchoLogToConsole);
        Loggers = LoggerFactory.Create(b =>
        {
            b.SetMinimumLevel(LogLevel.Trace);
            b.AddFilter("Microsoft", LogLevel.Warning);
            b.AddFilter("Microsoft.AspNetCore.Server.Kestrel.Connections", LogLevel.Error);
            b.AddProvider(FileLogger);
        });
        Log = Loggers.CreateLogger("Host");
        Hub = new StreamHub(Loggers.CreateLogger("StreamHub"));
        Selector = new EncoderSelector(settings.Source, settings.Options, Loggers.CreateLogger("EncoderSelector"));
        Supervisor = new PipelineSupervisor(settings.Options, settings.Source, Selector, Hub, Loggers.CreateLogger("Pipeline"), Loggers.CreateLogger("ffmpeg"));
        Certificates = new CertificateManager(settings.Paths.CertDir, Loggers.CreateLogger("Certificates"));
        Displays = new DisplayManager(settings.Options, settings.DisplayProvider, Loggers.CreateLogger("Displays"),
            wanted: () => Hub.ClientCount > 0, statePath: Path.Combine(settings.Paths.DataDir, "virtual-display.json"));
        Hub.ClientsChanged += OnClientsChangedForVirtualDisplay;
        Input = new Input.InputRouter(settings.Options, settings.InputInjector, () => Displays.CurrentRect, Loggers.CreateLogger("Input"));
        Pen = new Input.PenRouter(settings.Options, settings.PenInjector, settings.InputInjector, () => Displays.CurrentRect, Loggers.CreateLogger("Pen"));
        Assets = new EmbeddedAssets(overrideDir: settings.WwwOverrideDir);
        Pairing = new Security.DevicePairing(Path.Combine(settings.Paths.DataDir, "paired-devices.json"), Loggers.CreateLogger("Pairing"),
            () => Options.RequireApproval);
    }

    public static string Version =>
        typeof(HostRuntime).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

    public HostOptions Options => _settings.Options;
    public AppPaths Paths => _settings.Paths;
    public ICaptureSource Source => _settings.Source;
    public FileLoggerProvider FileLogger { get; }
    public ILoggerFactory Loggers { get; }
    public ILogger Log { get; }
    public StreamHub Hub { get; }
    public EncoderSelector Selector { get; }
    public PipelineSupervisor Supervisor { get; }
    public CertificateManager Certificates { get; }
    public DisplayManager Displays { get; }
    public Input.InputRouter Input { get; }
    public Input.PenRouter Pen { get; }
    public EmbeddedAssets Assets { get; }
    public Security.DevicePairing Pairing { get; }
    public SetupProgress Setup { get; } = new();
    public FfmpegInfo? Ffmpeg { get; private set; }
    public string? FfmpegProblem { get; private set; }
    public DateTime StartedAt { get; } = DateTime.Now;

    public async Task StartAsync()
    {
        Log.LogInformation("==== iPad Display host {Version} starting (pid {Pid}, {Os}, .NET {Net}) ====",
            Version, Environment.ProcessId, Environment.OSVersion, Environment.Version);
        Log.LogInformation("Data dir: {Dir}; capture source: {Source}", Paths.DataDir, Source.Description);
        Log.LogInformation("Options: {Json}", Options.ToJson().Replace("\r", "").Replace("\n", " ").Replace("  ", ""));

        await DetectFfmpegAsync();

        Certificates.Initialize(NetworkInfo.CertificateDnsNames(), NetworkInfo.CertificateIps());
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;

        _web = new WebServer(Options, Certificates, Hub, Assets, Loggers, GetStatus, reason => Supervisor.RequestRestart(reason),
            screen => Task.Run(() =>
            {
                try { Displays.OnClientScreen(screen); }
                catch (Exception ex) { Log.LogWarning(ex, "Resolution fitting failed"); }
            }), Input, Pen, Pairing, Setup);
        _inputWatchdog = new Timer(_ => Input.ReleaseStuck(), null, 5000, 5000);
        if (Displays.Available)
        {
            Displays.ResolveTarget(); // log the display layout and the chosen monitor at startup
            OnClientsChangedForVirtualDisplay(); // no iPad yet: detach a leftover virtual display after the grace period
        }
        await _web.StartAsync(_cts.Token);

        _supervisorTask = Task.Run(() => Supervisor.RunAsync(_cts.Token));

        foreach (var url in AccessUrls()) Log.LogInformation("iPad URL: {Url}", url);
    }

    public async Task DetectFfmpegAsync()
    {
        var path = FfmpegInfo.Locate(Options.FfmpegPath, Paths.DataDir);
        if (path == null)
        {
            FfmpegProblem = "ffmpeg를 찾을 수 없습니다. ffmpeg.exe를 프로그램 폴더에 두거나 config.json의 FfmpegPath를 지정하세요.";
            Log.LogError("ffmpeg not found (configured: '{Configured}'). Put ffmpeg.exe next to the host exe, in {Data}\\ffmpeg\\bin, or on PATH.",
                Options.FfmpegPath, Paths.DataDir);
            return;
        }
        try
        {
            var info = await FfmpegInfo.QueryAsync(path, _cts.Token);
            Log.LogInformation("ffmpeg: {Path} — {Version}", info.Path, info.VersionLine);
            var relevant = new[] { "hevc_nvenc", "hevc_amf", "hevc_qsv", "h264_nvenc", "h264_amf", "h264_qsv", "libx264", "libopenh264", "libx265" };
            Log.LogInformation("ffmpeg encoders available: {List}", string.Join(", ", relevant.Where(info.Encoders.Contains)));
            if (Source.RequiredFilter != null && !info.Filters.Contains(Source.RequiredFilter))
            {
                FfmpegProblem = $"이 ffmpeg 빌드에는 {Source.RequiredFilter} 필터가 없습니다. ffmpeg 6.1 이상(gyan.dev full/essentials 빌드)을 사용하세요.";
                Log.LogError("ffmpeg at {Path} has no '{Filter}' filter. Use FFmpeg 6.1+ (e.g. gyan.dev essentials/full build).", path, Source.RequiredFilter);
                return;
            }
            FfmpegProblem = null;
            Ffmpeg = info;
            Selector.Ffmpeg = info;
            Supervisor.Ffmpeg = info;
            Supervisor.Wake();
        }
        catch (Exception ex)
        {
            FfmpegProblem = "ffmpeg 실행 실패: " + ex.Message;
            Log.LogError(ex, "Could not run ffmpeg at {Path}", path);
        }
    }

    private void OnNetworkChanged(object? sender, EventArgs e)
    {
        // Debounce: adapters flap while a cable is (un)plugged.
        _certDebounce?.Dispose();
        _certDebounce = new Timer(_ =>
        {
            try
            {
                var addrs = NetworkInfo.LocalIPv4().Select(a => $"{a.Address} ({a.InterfaceName})");
                Log.LogInformation("Network addresses changed: {Addrs}", string.Join(", ", addrs));
                Certificates.EnsureServerCertificate(NetworkInfo.CertificateDnsNames(), NetworkInfo.CertificateIps());
            }
            catch (Exception ex)
            {
                Log.LogWarning(ex, "Certificate refresh after network change failed");
            }
        }, null, 2000, Timeout.Infinite);
    }

    public IReadOnlyList<string> AccessUrls()
    {
        var list = new List<string>();
        foreach (var a in NetworkInfo.LocalIPv4()) list.Add($"https://{a.Address}:{Options.HttpsPort}/");
        list.Add($"https://{NetworkInfo.HostName().ToLowerInvariant()}.local:{Options.HttpsPort}/");
        return list;
    }

    public IReadOnlyList<string> SetupUrls() =>
        NetworkInfo.LocalIPv4().Select(a => $"http://{a.Address}:{Options.HttpPort}/setup").ToList();

    /// <summary>
    /// 120 Hz experiment: the iPad reports how fast its browser refreshes the page. If that is well below the
    /// capture frame rate, frames are encoded and sent but never shown.
    /// </summary>
    public string? RefreshWarning()
    {
        if (Options.FrameRate < 90) return null;
        foreach (var c in Hub.Clients)
        {
            if (c.Caps.Screen is { ValueKind: System.Text.Json.JsonValueKind.Object } s
                && s.TryGetProperty("displayHz", out var v) && v.TryGetInt32(out var hz) && hz > 0 && hz < Options.FrameRate * 0.8)
            {
                return $"iPad가 {hz}Hz로 그리고 있어 {Options.FrameRate}fps를 다 보여 주지 못합니다. " +
                       "iPad 설정 › 앱 › Safari › 고급 › Feature Flags에서 'Prefer Page Rendering Updates near 60fps'를 끄면 120Hz로 그릴 수 있습니다.";
            }
        }
        return null;
    }

    public object GetStatus()
    {
        var (fps, bps) = Hub.Rates();
        var cfg = Hub.Config;
        return new
        {
            version = Version,
            buildId = Assets.BuildId,
            uptimeSec = (int)(DateTime.Now - StartedAt).TotalSeconds,
            ffmpeg = new { path = Ffmpeg?.Path, version = Ffmpeg?.VersionLine, problem = FfmpegProblem },
            pipeline = new
            {
                state = Supervisor.State.ToString(),
                detail = Supervisor.StateDetail,
                encoder = Supervisor.CurrentProfile?.Id,
                pid = Supervisor.FfmpegPid,
                streamingSince = Supervisor.StreamingSince,
                starts = Supervisor.StartCount,
                lastError = Supervisor.LastError,
                lastErrorAt = Supervisor.LastErrorAt,
                command = Supervisor.LastCommandLine,
            },
            stream = new
            {
                generation = Hub.Generation,
                codec = cfg?.CodecString,
                framesIn = Hub.FramesIn,
                keyframesIn = Hub.KeyframesIn,
                lastFrameAt = Hub.LastFrameAt,
                fps = Math.Round(fps, 1),
                mbps = Math.Round(bps / 1e6, 2),
            },
            display = Displays.Status(),
            quality = new { preset = Options.QualityPreset, quality = Options.EffectiveQuality, bitrateMbps = Options.EffectiveBitrateMbps, frameRate = Options.FrameRate },
            refreshWarning = RefreshWarning(),
            setup = new { step = Setup.Latest.Step.ToString(), address = Setup.Latest.Address },
            pairing = new { required = Options.RequireApproval, devices = Pairing.Devices.Count, pending = Pairing.Pending.Count },
            input = new { allowed = Options.AllowInput, available = Input.Available, events = Input.EventCount, pen = Pen.Mode, penSamples = Pen.SampleCount },
            encoderProbes = Selector.Results.Select(r => new { id = r.ProfileId, ok = r.Ok, message = r.Message, at = r.At, ms = (int)r.Took.TotalMilliseconds }),
            clients = Hub.Clients.Select(c => new
            {
                id = c.Id,
                remote = c.Remote,
                connectedAt = c.ConnectedAt,
                h264 = c.Caps.H264,
                hevc = c.Caps.Hevc,
                framesSent = c.FramesSent,
                framesDropped = c.FramesDropped,
                congestionEvents = c.CongestionEvents,
                resyncs = c.Resyncs,
                queuedMessages = c.QueuedMessages,
                queuedKb = c.QueuedVideoBytes / 1024,
                waitingForKey = c.WaitingForKey,
                clientStats = c.LastClientStats,
            }),
            urls = AccessUrls(),
            setupUrls = SetupUrls(),
        };
    }

    public async ValueTask DisposeAsync()
    {
        Log.LogInformation("Shutting down");
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        _cts.Cancel();
        if (_supervisorTask != null)
        {
            try { await _supervisorTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        }
        if (_web != null) await _web.DisposeAsync();
        _certDebounce?.Dispose();
        _inputWatchdog?.Dispose();
        lock (_virtualOffLock) _virtualOffTimer?.Dispose();
        if (Options.ManageVirtualDisplay && Displays.Available)
        {
            try { Displays.DetachVirtual("host exit"); } catch (Exception ex) { Log.LogWarning(ex, "Detach on exit failed"); }
        }
        Log.LogInformation("==== stopped ====");
        Loggers.Dispose();
        FileLogger.Dispose();
    }
}
