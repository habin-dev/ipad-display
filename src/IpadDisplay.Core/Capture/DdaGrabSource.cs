using System.Globalization;
using IpadDisplay.Core.Config;
using IpadDisplay.Core.Media;

namespace IpadDisplay.Core.Capture;

/// <summary>
/// Windows Desktop Duplication capture via ffmpeg's ddagrab filter (frames stay on the GPU as D3D11 textures).
/// </summary>
public sealed class DdaGrabSource : ICaptureSource
{
    private readonly Func<CaptureTarget>? _target;

    /// <param name="target">Resolves which DXGI adapter/output to capture right before each ffmpeg start.
    /// Null: output <c>OutputIndex</c> of the default adapter (P0 behaviour).</param>
    public DdaGrabSource(Func<CaptureTarget>? target = null) => _target = target;

    private CaptureTarget Target(HostOptions o) => _target?.Invoke() ?? new CaptureTarget(0, o.OutputIndex);

    // GPU frames straight into the encoder; the "/dl" variants download to system memory first (slower, but
    // works when the encoder and the captured output live on different adapters, e.g. hybrid laptops).
    private const string Download = "hwdownload,format=bgra,format=nv12";

    public string Description => "ddagrab (DXGI Desktop Duplication)";

    public string? RequiredFilter => "ddagrab";

    // Seen when the session is locked / on the secure desktop (UAC) / during a display mode switch:
    //   "Desktop duplication access denied"           DuplicateOutput -> E_ACCESSDENIED
    //   "AcquireNextFrame failed: 887a0026"           DXGI_ERROR_ACCESS_LOST
    //   "DDA ReleaseFrame failed"                     follows ACCESS_LOST
    //   "887a0001" / "887a0004"                       DXGI_ERROR_INVALID_CALL / UNSUPPORTED while switching
    private static readonly string[] CaptureUnavailableMarkers =
    {
        "Desktop duplication access denied",
        "887a0026",
        "887A0026",
        "DDA ReleaseFrame failed",
        "80070005",
        "Output parameters changed",   // resolution/format of the captured output changed: restart
    };

    public bool IsCaptureUnavailable(string ffmpegErrorOutput) =>
        CaptureUnavailableMarkers.Any(m => ffmpegErrorOutput.Contains(m, StringComparison.Ordinal));

    public IReadOnlyList<string> InputArgs(HostOptions o, bool probe)
    {
        // dup_frames=0: only emit frames when the desktop changes (static desktop = ~0 bandwidth).
        // The probe needs frames immediately even on a static desktop, so it duplicates.
        return new[] { "-f", "lavfi", "-i", Graph(o, probe, Target(o).Output) };
    }

    private static string Graph(HostOptions o, bool probe, int outputIndex) =>
        string.Format(CultureInfo.InvariantCulture,
            "ddagrab=output_idx={0}:framerate={1}:dup_frames={2}:draw_mouse=1", outputIndex, probe ? 30 : o.FrameRate, probe ? 1 : 0);

    public IReadOnlyList<string> VideoArgs(HostOptions o, EncoderProfile profile, bool probe)
    {
        var t = Target(o);
        if (t.Adapter == 0)
        {
            // Default adapter: the lavfi input form proven in P0.
            var list = new List<string> { "-f", "lavfi", "-i", Graph(o, probe, t.Output) };
            if (!string.IsNullOrEmpty(profile.Filter)) list.AddRange(new[] { "-vf", profile.Filter });
            return list;
        }
        // Output on another GPU: ddagrab captures outputs of the adapter that owns its D3D11 device, so hand it
        // a device on that adapter. The hw device only reaches filters of a filtergraph, hence filter_complex.
        var chain = Graph(o, probe, t.Output) + (string.IsNullOrEmpty(profile.Filter) ? "" : "," + profile.Filter);
        return new[]
        {
            "-init_hw_device", $"d3d11va=dda:{t.Adapter}", "-filter_hw_device", "dda",
            "-filter_complex", chain + "[v]", "-map", "[v]",
        };
    }

    public IReadOnlyList<EncoderProfile> Candidates(VideoCodec codec)
    {
        var c = codec == VideoCodec.Hevc ? "hevc" : "h264";
        var list = new List<EncoderProfile>
        {
            new($"{c}_nvenc", $"{c}_nvenc", codec, EncoderVendor.Nvenc, null),
            new($"{c}_nvenc/dl", $"{c}_nvenc", codec, EncoderVendor.Nvenc, Download),
            new($"{c}_amf", $"{c}_amf", codec, EncoderVendor.Amf, null),
            new($"{c}_amf/dl", $"{c}_amf", codec, EncoderVendor.Amf, Download),
            new($"{c}_qsv", $"{c}_qsv", codec, EncoderVendor.Qsv, "hwmap=derive_device=qsv,format=qsv"),
            new($"{c}_qsv/dl", $"{c}_qsv", codec, EncoderVendor.Qsv, Download),
        };
        if (codec == VideoCodec.H264)
        {
            // CPU fallbacks: x264 when the user supplies a GPL ffmpeg, OpenH264 in the bundled LGPL build.
            list.Add(new("libx264", "libx264", codec, EncoderVendor.Software, "hwdownload,format=bgra,format=yuv420p"));
            list.Add(new("libopenh264", "libopenh264", codec, EncoderVendor.Software, "hwdownload,format=bgra,format=yuv420p"));
        }
        return list;
    }
}
