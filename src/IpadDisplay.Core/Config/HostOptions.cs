using System.Text.Json;
using System.Text.Json.Serialization;

namespace IpadDisplay.Core.Config;

/// <summary>
/// User-editable settings, stored as config.json in the data directory.
/// Missing fields fall back to the defaults below; unknown fields are ignored.
/// </summary>
public sealed class HostOptions
{
    /// <summary>Plain HTTP port. Only serves the certificate setup page and the CA certificate.</summary>
    public int HttpPort { get; set; } = 8080;

    /// <summary>HTTPS + WebSocket port used by the iPad client.</summary>
    public int HttpsPort { get; set; } = 8443;

    /// <summary>Full path to ffmpeg(.exe). Empty = auto-detect (next to the exe, data dir, then PATH).</summary>
    public string FfmpegPath { get; set; } = "";

    /// <summary>"auto" (HEVC if the iPad and an encoder support it, else H.264), "hevc" or "h264".</summary>
    public string Codec { get; set; } = "auto";

    /// <summary>"auto" or an exact ffmpeg encoder name (e.g. "h264_nvenc") to force it.</summary>
    public string Encoder { get; set; } = "auto";

    /// <summary>
    /// Which monitor to capture: "auto" (a virtual display if one exists, else the primary monitor),
    /// "primary", a device name such as "DISPLAY3", or "index:N" (DXGI output N of the first GPU).
    /// </summary>
    public string Display { get; set; } = "auto";

    /// <summary>
    /// When capturing a virtual display, switch it to the iPad's resolution and orientation automatically
    /// (only to modes the display driver offers; real monitors are never changed).
    /// </summary>
    public bool AutoResolution { get; set; } = true;

    /// <summary>
    /// Attach the virtual display to the desktop only while an iPad is connected, and detach it
    /// <see cref="VirtualDisplayOffDelaySeconds"/> after the last iPad disconnects (and when the host exits).
    /// </summary>
    public bool ManageVirtualDisplay { get; set; } = true;

    /// <summary>Grace period before the virtual display is detached, so a brief iPad sleep/app switch does not shuffle windows.</summary>
    public int VirtualDisplayOffDelaySeconds { get; set; } = 5;

    /// <summary>Start the host (in the tray) when you sign in to Windows.</summary>
    public bool StartWithWindows { get; set; } = true;

    /// <summary>
    /// P2: let the iPad control the mouse (tap = click, drag, long press = right click, two-finger scroll).
    /// Anyone who can reach the host on the LAN could then control the PC; turn off on untrusted networks.
    /// </summary>
    public bool AllowInput { get; set; } = true;

    /// <summary>
    /// P3: Apple Pencil as a real Windows pen ("pen": pressure, tilt, hover via Windows Ink) or as a mouse
    /// ("mouse"). "pen" falls back to the mouse automatically if pen injection is not possible.
    /// </summary>
    public string PenMode { get; set; } = "pen";

    /// <summary>Legacy (P0): ddagrab output_idx on the first GPU. Used only when Display is empty.</summary>
    public int OutputIndex { get; set; } = 0;

    /// <summary>Capture frame rate cap.</summary>
    public int FrameRate { get; set; } = 60;

    /// <summary>
    /// P4: "sharp" (text first, wired/strong Wi-Fi), "balanced" (default), "saver" (weak Wi-Fi) or "custom"
    /// (use <see cref="Quality"/> and <see cref="BitrateMbps"/> as written).
    /// </summary>
    public string QualityPreset { get; set; } = "balanced";

    /// <summary>Bitrate cap in Mbit/s (quality mode is constant-quality with this as the ceiling). Used with QualityPreset "custom".</summary>
    public int BitrateMbps { get; set; } = 30;

    /// <summary>Constant-quality target (lower = sharper, bigger). Mapped to cq/crf/qp of the chosen encoder. Used with QualityPreset "custom".</summary>
    public int Quality { get; set; } = 20;

    /// <summary>The presets: (constant-quality target, bitrate cap in Mbit/s).</summary>
    public static readonly IReadOnlyDictionary<string, (int Quality, int BitrateMbps)> Presets = new Dictionary<string, (int, int)>
    {
        ["sharp"] = (17, 60),
        ["balanced"] = (20, 30),
        ["saver"] = (25, 12),
    };

    /// <summary>Quality actually used (preset or custom).</summary>
    public int EffectiveQuality => Presets.TryGetValue(QualityPreset, out var p) ? p.Quality : Quality;

    /// <summary>Bitrate cap actually used (preset or custom).</summary>
    public int EffectiveBitrateMbps => Presets.TryGetValue(QualityPreset, out var p) ? p.BitrateMbps : BitrateMbps;

    /// <summary>Keyframe interval in seconds.</summary>
    public double GopSeconds { get; set; } = 1.0;

    /// <summary>Stop ffmpeg this many seconds after the last client disconnects.</summary>
    public int IdleStopSeconds { get; set; } = 30;

    /// <summary>
    /// If clients are connected and no frame arrived for this long, restart ffmpeg (guards against a hung
    /// capture; with dup_frames=0 a static desktop legitimately produces no frames, so keep this generous).
    /// 0 disables.
    /// </summary>
    public int StallRestartSeconds { get; set; } = 90;

    /// <summary>Congestion: when a client's unsent video exceeds this age (ms), drop until next keyframe.</summary>
    public int MaxQueueDelayMs { get; set; } = 150;

    /// <summary>Congestion: when a client's unsent video exceeds this many bytes, drop until next keyframe.</summary>
    public int MaxQueueBytes { get; set; } = 6 * 1024 * 1024;

    /// <summary>Per-encoder argument overrides: encoder name -> extra args replacing the built-in tuning args.</summary>
    public Dictionary<string, string> EncoderArgs { get; set; } = new();

    /// <summary>Only accept connections from loopback / private / link-local addresses.</summary>
    public bool LanOnly { get; set; } = true;

    /// <summary>A new iPad must be allowed on the PC (popup with a matching code) before it can view or control it.</summary>
    public bool RequireApproval { get; set; } = true;

    /// <summary>Once a day, ask GitHub whether a newer release exists and offer it in the tray (nothing is installed automatically).</summary>
    public bool CheckForUpdates { get; set; } = true;

    /// <summary>
    /// Which installer run's "check for updates" choice has already been copied into this file (a timestamp the
    /// installer writes). Each install or update applies its choice once; afterwards the settings window wins.
    /// </summary>
    public string InstallerChoiceApplied { get; set; } = "";

    /// <summary>Minimum log level: Trace, Debug, Information, Warning, Error.</summary>
    public string LogLevel { get; set; } = "Information";

    /// <summary>Days of log files to keep.</summary>
    public int LogRetentionDays { get; set; } = 7;

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static HostOptions LoadOrCreate(string path, Action<string>? warn = null)
    {
        HostOptions options;
        if (File.Exists(path))
        {
            try
            {
                options = JsonSerializer.Deserialize<HostOptions>(File.ReadAllText(path), JsonOptions) ?? new HostOptions();
            }
            catch (Exception ex)
            {
                // Never refuse to start because of a typo: keep the broken file for the user and use defaults.
                warn?.Invoke($"config.json could not be parsed ({ex.Message}); using defaults. The file was left untouched.");
                return new HostOptions().Normalize();
            }
        }
        else
        {
            options = new HostOptions();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, JsonSerializer.Serialize(options, JsonOptions));
            }
            catch (Exception ex)
            {
                warn?.Invoke($"Could not write default config to {path}: {ex.Message}");
            }
        }
        return options.Normalize();
    }

    public HostOptions Normalize()
    {
        Codec = (Codec ?? "auto").Trim().ToLowerInvariant();
        QualityPreset = (QualityPreset ?? "balanced").Trim().ToLowerInvariant();
        if (QualityPreset != "custom" && !Presets.ContainsKey(QualityPreset)) QualityPreset = "balanced";
        if (Codec is not ("auto" or "hevc" or "h264")) Codec = "auto";
        Encoder = string.IsNullOrWhiteSpace(Encoder) ? "auto" : Encoder.Trim();
        FrameRate = Math.Clamp(FrameRate, 1, 240);
        BitrateMbps = Math.Clamp(BitrateMbps, 1, 500);
        Quality = Math.Clamp(Quality, 0, 51);
        GopSeconds = Math.Clamp(GopSeconds, 0.25, 10);
        IdleStopSeconds = Math.Max(0, IdleStopSeconds);
        VirtualDisplayOffDelaySeconds = Math.Clamp(VirtualDisplayOffDelaySeconds, 0, 3600);
        StallRestartSeconds = Math.Max(0, StallRestartSeconds);
        MaxQueueDelayMs = Math.Clamp(MaxQueueDelayMs, 20, 5000);
        MaxQueueBytes = Math.Clamp(MaxQueueBytes, 256 * 1024, 256 * 1024 * 1024);
        LogRetentionDays = Math.Clamp(LogRetentionDays, 1, 365);
        EncoderArgs ??= new();
        FfmpegPath ??= "";
        PenMode = string.Equals(PenMode?.Trim(), "mouse", StringComparison.OrdinalIgnoreCase) ? "mouse" : "pen";
        Display = string.IsNullOrWhiteSpace(Display) ? (OutputIndex != 0 ? $"index:{OutputIndex}" : "auto") : Display.Trim();
        return this;
    }

    /// <summary>
    /// Copies the installer's update-check choice into these settings if that install run has not been applied yet.
    /// Returns true when something changed (the caller saves the file).
    /// </summary>
    public bool ApplyInstallerChoice(bool? checkForUpdates, string? stamp)
    {
        if (checkForUpdates is null || string.IsNullOrWhiteSpace(stamp) || stamp == InstallerChoiceApplied) return false;
        CheckForUpdates = checkForUpdates.Value;
        InstallerChoiceApplied = stamp;
        return true;
    }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    /// <summary>Writes the current settings (used by the tray menu). The previous file is kept as config.json.bak.</summary>
    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path)) File.Copy(path, path + ".bak", overwrite: true);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, ToJson());
        File.Move(tmp, path, overwrite: true);
    }
}
