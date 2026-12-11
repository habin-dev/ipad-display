using System.Diagnostics;
using IpadDisplay.Core.Capture;
using IpadDisplay.Core.Media;

namespace IpadDisplay.Tests;

public class VideoConfigTests
{
    [Fact]
    public void AvcCodecStringFromAvcC()
    {
        var avcC = new byte[] { 1, 0x64, 0x00, 0x33, 0xFF, 0xE1, 0, 0 };
        var cfg = VideoConfig.FromAvcC(avcC);
        Assert.Equal("avc1.640033", cfg.CodecString);
        Assert.Equal(4, cfg.NalLengthSize);
        Assert.Equal(VideoCodec.H264, cfg.Codec);
    }

    [Fact]
    public void HevcCodecStringMainProfile()
    {
        var hvcC = new byte[23];
        hvcC[0] = 1;
        hvcC[1] = 0x01;                     // space 0, main tier, profile 1 (Main)
        hvcC[2] = 0x60;                     // compat flags: bits 1 and 2
        hvcC[6] = 0xB0;                     // progressive, interlaced=0, non-packed, frame-only
        hvcC[12] = 153;                     // level 5.1
        hvcC[21] = 0x0F;                    // lengthSizeMinusOne = 3
        var cfg = VideoConfig.FromHvcC(hvcC);
        Assert.Equal("hvc1.1.6.L153.B0", cfg.CodecString);
        Assert.Equal(4, cfg.NalLengthSize);
    }

    [Fact]
    public void HevcCodecStringHighTierMain10()
    {
        var hvcC = new byte[23];
        hvcC[0] = 1;
        hvcC[1] = 0x22;                     // high tier, profile 2 (Main 10)
        hvcC[2] = 0x20;                     // compat flag bit 2 -> reversed 0x4
        hvcC[12] = 120;
        Assert.Equal("hvc1.2.4.H120", VideoConfig.FromHvcC(hvcC).CodecString);
    }

    [Fact]
    public void RejectsGarbage()
    {
        Assert.Throws<FormatException>(() => VideoConfig.FromAvcC(new byte[] { 0, 1, 2 }));
        Assert.Throws<FormatException>(() => VideoConfig.FromHvcC(new byte[10]));
    }

    [Fact]
    public void BuildsAvcCFromInbandParameterSets()
    {
        var sps = new byte[] { 0x67, 0x64, 0x00, 0x29, 0xAC };
        var pps = new byte[] { 0x68, 0xEE, 0x3C };
        var avcC = VideoConfig.BuildAvcCFromNalus(new ReadOnlyMemory<byte>[] { sps, pps, new byte[] { 0x65, 1, 2 } });
        Assert.NotNull(avcC);
        Assert.Equal("avc1.640029", VideoConfig.FromAvcC(avcC!).CodecString);
        Assert.Null(VideoConfig.BuildAvcCFromNalus(new ReadOnlyMemory<byte>[] { new byte[] { 0x65, 1 } }));
    }

    [Fact]
    public void SplitsLengthPrefixedNalus()
    {
        var data = new byte[] { 0, 0, 0, 2, 0xAA, 0xBB, 0, 0, 0, 1, 0xCC, 0, 0, 0, 9 /* truncated */ };
        var nalus = VideoConfig.SplitNalus(data, 4).Select(n => n.ToArray()).ToList();
        Assert.Equal(2, nalus.Count);
        Assert.Equal(new byte[] { 0xAA, 0xBB }, nalus[0]);
        Assert.Equal(new byte[] { 0xCC }, nalus[1]);
    }
}

public class FlvReaderTests
{
    [Fact]
    public void ParsesLegacyAvcTags()
    {
        var header = FlvReader.ParseVideoTag(new byte[] { 0x17, 0, 0, 0, 0, 1, 0x64, 0, 0x29 }, 0)!.Value;
        Assert.Equal(FlvPacketKind.SequenceHeader, header.Kind);
        Assert.Equal(new byte[] { 1, 0x64, 0, 0x29 }, header.Data);

        var key = FlvReader.ParseVideoTag(new byte[] { 0x17, 1, 0, 0, 0, 0, 0, 0, 1, 0x65 }, 40)!.Value;
        Assert.True(key.IsKeyframe);
        Assert.Equal(FlvPacketKind.Frame, key.Kind);
        Assert.Equal(40u, key.TimestampMs);

        var delta = FlvReader.ParseVideoTag(new byte[] { 0x27, 1, 0, 0, 0, 0, 0, 0, 1, 0x41 }, 80)!.Value;
        Assert.False(delta.IsKeyframe);
    }

    [Fact]
    public void ParsesEnhancedHevcTags()
    {
        var seq = FlvReader.ParseVideoTag(new byte[] { 0x90, (byte)'h', (byte)'v', (byte)'c', (byte)'1', 1, 2 }, 0)!.Value;
        Assert.Equal(FlvPacketKind.SequenceHeader, seq.Kind);
        Assert.Equal(VideoCodec.Hevc, seq.Codec);
        Assert.Equal(new byte[] { 1, 2 }, seq.Data);

        var keyX = FlvReader.ParseVideoTag(new byte[] { 0x93, (byte)'h', (byte)'v', (byte)'c', (byte)'1', 9 }, 0)!.Value;
        Assert.True(keyX.IsKeyframe);
        Assert.Equal(new byte[] { 9 }, keyX.Data);

        var deltaWithCts = FlvReader.ParseVideoTag(new byte[] { 0xA1, (byte)'h', (byte)'v', (byte)'c', (byte)'1', 0, 0, 0, 7 }, 0)!.Value;
        Assert.False(deltaWithCts.IsKeyframe);
        Assert.Equal(new byte[] { 7 }, deltaWithCts.Data);

        Assert.Null(FlvReader.ParseVideoTag(new byte[] { 0x90, (byte)'a', (byte)'v', (byte)'0', (byte)'1' }, 0));
    }

    public static IEnumerable<object[]> Encoders() => new[]
    {
        new object[] { "libx264", "-preset ultrafast -tune zerolatency", "avc1." },
        new object[] { "libx265", "-preset ultrafast -tune zerolatency -x265-params log-level=error", "hvc1." },
        new object[] { "libopenh264", "-rc_mode quality -b:v 4M -maxrate 4M -allow_skip_frames 0", "avc1." }, // bundled LGPL build
    };

    /// <summary>Real ffmpeg output through the same reader + resolver the pipeline uses.</summary>
    [Theory]
    [MemberData(nameof(Encoders))]
    public async Task ParsesRealFfmpegOutput(string encoder, string tuning, string codecPrefix)
    {
        var ffmpeg = FfmpegInfo.Locate("", Path.GetTempPath());
        if (ffmpeg == null) return; // ffmpeg not installed: nothing to test against
        if (!(await FfmpegInfo.QueryAsync(ffmpeg, CancellationToken.None)).Encoders.Contains(encoder)) return; // not in this build
        var psi = new ProcessStartInfo(ffmpeg)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in $"-hide_banner -loglevel error -f lavfi -i testsrc2=size=320x240:rate=30 -frames:v 75 -vf format=yuv420p -c:v {encoder} {tuning} -g 30 -bf 0 -f flv -flvflags no_duration_filesize pipe:1".Split(' '))
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        _ = p.StandardError.ReadToEndAsync();

        var resolver = new ConfigResolver();
        int frames = 0, keys = 0;
        bool firstIsKey = false;
        await foreach (var pkt in new FlvReader(p.StandardOutput.BaseStream).ReadAsync(CancellationToken.None))
        {
            var ev = resolver.Process(pkt);
            Assert.Null(ev.Error);
            if (ev.Frame is { } f)
            {
                Assert.NotNull(resolver.Config); // config always precedes frames
                if (frames == 0) firstIsKey = f.IsKeyframe;
                frames++;
                if (f.IsKeyframe) keys++;
                // Every frame must be well-formed length-prefixed NAL units.
                var total = VideoConfig.SplitNalus(f.Data, resolver.Config!.NalLengthSize).Sum(n => n.Length + resolver.Config.NalLengthSize);
                Assert.Equal(f.Data.Length, total);
            }
        }
        await p.WaitForExitAsync();
        Assert.Equal(75, frames);
        Assert.True(firstIsKey);
        Assert.InRange(keys, 3, 4);
        Assert.StartsWith(codecPrefix, resolver.Config!.CodecString);
    }
}
