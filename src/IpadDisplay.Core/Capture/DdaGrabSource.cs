using System.Globalization;
using IpadDisplay.Core.Config;
using IpadDisplay.Core.Media;

namespace IpadDisplay.Core.Capture;

/// <summary>
/// Windows Desktop Duplication capture via ffmpeg's ddagrab filter (frames stay on the GPU as D3D11 textures).
/// </summary>
public sealed class DdaGrabSource : ICaptureSource
{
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
    };

    public bool IsCaptureUnavailable(string ffmpegErrorOutput) =>
        CaptureUnavailableMarkers.Any(m => ffmpegErrorOutput.Contains(m, StringComparison.Ordinal));

    public IReadOnlyList<string> InputArgs(HostOptions o, bool probe)
    {
        // dup_frames=0: only emit frames when the desktop changes (static desktop = ~0 bandwidth).
        // The probe needs frames immediately even on a static desktop, so it duplicates.
        var fps = probe ? 30 : o.FrameRate;
        var graph = string.Format(CultureInfo.InvariantCulture,
            "ddagrab=output_idx={0}:framerate={1}:dup_frames={2}:draw_mouse=1", o.OutputIndex, fps, probe ? 1 : 0);
        return new[] { "-f", "lavfi", "-i", graph };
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
            list.Add(new("libx264", "libx264", codec, EncoderVendor.Software, "hwdownload,format=bgra,format=yuv420p"));
        return list;
    }
}
