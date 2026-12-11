using IpadDisplay.Core.Config;
using IpadDisplay.Core.Media;

namespace IpadDisplay.Core.Capture;

public enum EncoderVendor
{
    Nvenc,
    Amf,
    Qsv,
    Software,
}

/// <summary>
/// One concrete way of encoding: an ffmpeg encoder plus the filter chain that feeds it from the capture source.
/// The same encoder can appear twice: once fed GPU frames directly, once via hwdownload (slower, more compatible).
/// </summary>
public sealed record EncoderProfile(string Id, string EncoderName, VideoCodec Codec, EncoderVendor Vendor, string? Filter)
{
    public override string ToString() => Id;
}

/// <summary>Where frames come from (ddagrab on Windows, a test pattern for development).</summary>
public interface ICaptureSource
{
    string Description { get; }

    /// <summary>ffmpeg input arguments. <paramref name="probe"/> = short self-test run that must produce frames quickly.</summary>
    IReadOnlyList<string> InputArgs(HostOptions options, bool probe);

    /// <summary>
    /// Input + filter arguments for one run. Default: <see cref="InputArgs"/> followed by "-vf filter".
    /// Sources that need a filter_complex (e.g. a capture device on another GPU) override this.
    /// </summary>
    IReadOnlyList<string> VideoArgs(HostOptions options, EncoderProfile profile, bool probe)
    {
        var list = new List<string>(InputArgs(options, probe));
        if (!string.IsNullOrEmpty(profile.Filter)) list.AddRange(new[] { "-vf", profile.Filter });
        return list;
    }

    /// <summary>Candidate encoders for a codec, in priority order.</summary>
    IReadOnlyList<EncoderProfile> Candidates(VideoCodec codec);

    /// <summary>ffmpeg filter that must exist for this source (e.g. "ddagrab"), or null.</summary>
    string? RequiredFilter { get; }

    /// <summary>
    /// True when ffmpeg's error output means the capture itself is temporarily impossible (lock screen, UAC
    /// secure desktop, display mode switch) rather than the encoder being broken. Such failures must not make
    /// the host blame or skip encoders; it just waits until capture works again.
    /// </summary>
    bool IsCaptureUnavailable(string ffmpegErrorOutput) => false;
}

public static class EncoderTuning
{
    /// <summary>
    /// Low-latency, text-friendly tuning per encoder family. Constant quality with a bitrate ceiling: a static
    /// desktop then looks crisp, while bursts (scrolling, video) are capped. No B-frames anywhere.
    /// Users can replace these per encoder via config.json "EncoderArgs".
    /// </summary>
    public static IReadOnlyList<string> DefaultArgs(EncoderProfile p, HostOptions o)
    {
        var rate = $"{o.EffectiveBitrateMbps}M";
        var q = o.EffectiveQuality.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var hevc = p.Codec == VideoCodec.Hevc;
        return p.EncoderName switch
        {
            "h264_nvenc" or "hevc_nvenc" => new[]
            {
                "-preset", "p4", "-tune", "ull", "-rc", "vbr", "-cq", q, "-b:v", "0", "-maxrate", rate, "-bufsize", rate,
                "-zerolatency", "1", "-delay", "0", "-rc-lookahead", "0", "-forced-idr", "1",
                "-profile:v", hevc ? "main" : "high",
            },
            "h264_amf" or "hevc_amf" => new[]
            {
                "-usage", "ultralowlatency", "-quality", "speed", "-rc", "vbr_latency", "-b:v", rate, "-maxrate", rate,
            },
            "h264_qsv" or "hevc_qsv" => new[]
            {
                "-preset", "veryfast", "-async_depth", "1", "-b:v", rate, "-maxrate", rate,
            },
            "libx264" => new[]
            {
                "-preset", "superfast", "-tune", "zerolatency", "-crf", q, "-maxrate", rate, "-bufsize", rate, "-profile:v", "high",
            },
            // Constrained Baseline (no B-frames, decodes everywhere); never skips frames to hit the rate.
            "libopenh264" => new[]
            {
                "-rc_mode", "quality", "-b:v", rate, "-maxrate", rate, "-allow_skip_frames", "0",
            },
            "libx265" => new[]
            {
                "-preset", "ultrafast", "-tune", "zerolatency", "-crf", q, "-x265-params", "log-level=error:frame-threads=1",
            },
            _ => Array.Empty<string>(),
        };
    }

    public static IReadOnlyList<string> Args(EncoderProfile p, HostOptions o)
    {
        if (o.EncoderArgs.TryGetValue(p.EncoderName, out var custom) && !string.IsNullOrWhiteSpace(custom))
            return SplitArgs(custom);
        return DefaultArgs(p, o);
    }

    /// <summary>Splits a command-line fragment on whitespace, honouring double quotes.</summary>
    public static List<string> SplitArgs(string s)
    {
        var list = new List<string>();
        var cur = new System.Text.StringBuilder();
        bool inQuotes = false, any = false;
        foreach (var ch in s)
        {
            if (ch == '"') { inQuotes = !inQuotes; any = true; continue; }
            if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (any) { list.Add(cur.ToString()); cur.Clear(); any = false; }
                continue;
            }
            cur.Append(ch);
            any = true;
        }
        if (any) list.Add(cur.ToString());
        return list;
    }
}

public static class FfmpegCommand
{
    /// <summary>Full ffmpeg argument list: capture -> encode -> FLV on stdout.</summary>
    public static List<string> Build(ICaptureSource source, EncoderProfile p, HostOptions o, bool probe)
    {
        var gopFrames = Math.Max(1, (int)Math.Round(o.FrameRate * o.GopSeconds));
        var gopSec = o.GopSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        var args = new List<string> { "-hide_banner", "-nostdin", "-nostats", "-loglevel", "warning" };
        args.AddRange(source.VideoArgs(o, p, probe));
        args.AddRange(new[] { "-an", "-sn", "-dn", "-c:v", p.EncoderName });
        args.AddRange(EncoderTuning.Args(p, o));
        args.AddRange(new[]
        {
            "-g", gopFrames.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-bf", "0",
            // Time-based keyframes too: with dup_frames=0 frame counts do not track wall time.
            "-force_key_frames", $"expr:gte(t,n_forced*{gopSec})",
            "-fps_mode", "passthrough",
        });
        if (probe) args.AddRange(new[] { "-frames:v", "3" });
        args.AddRange(new[] { "-flush_packets", "1", "-flvflags", "no_duration_filesize", "-f", "flv", "pipe:1" });
        return args;
    }

    public static string ToDisplayString(IEnumerable<string> args) =>
        string.Join(' ', args.Select(a => a.Length == 0 || a.Any(char.IsWhiteSpace) || a.Contains('"') ? "\"" + a.Replace("\"", "\\\"") + "\"" : a));
}
