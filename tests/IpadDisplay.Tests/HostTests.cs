using System.Net;
using System.Security.Cryptography.X509Certificates;
using IpadDisplay.Core.Capture;
using IpadDisplay.Core.Certificates;
using IpadDisplay.Core.Config;
using IpadDisplay.Core.Media;
using IpadDisplay.Core.Web;
using Microsoft.Extensions.Logging.Abstractions;

namespace IpadDisplay.Tests;

public class OptionsTests
{
    [Fact]
    public void BrokenConfigFallsBackToDefaultsWithoutOverwriting()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var path = Path.Combine(dir, "config.json");
        File.WriteAllText(path, "{ \"HttpPort\": 9000, oops");
        string? warning = null;
        var o = HostOptions.LoadOrCreate(path, w => warning = w);
        Assert.Equal(8080, o.HttpPort);
        Assert.NotNull(warning);
        Assert.Contains("oops", File.ReadAllText(path));
    }

    [Fact]
    public void CreatesDefaultsAndNormalizes()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var path = Path.Combine(dir, "config.json");
        var o = HostOptions.LoadOrCreate(path);
        Assert.True(File.Exists(path));
        File.WriteAllText(path, "{ // comment\n \"codec\": \"HEVC\", \"frameRate\": 1000, \"quality\": -3, }");
        o = HostOptions.LoadOrCreate(path);
        Assert.Equal("hevc", o.Codec);
        Assert.Equal(240, o.FrameRate);
        Assert.Equal(0, o.Quality);
    }
}

public class CommandTests
{
    [Fact]
    public void DdaGrabUsesDupFramesZeroExceptForProbe()
    {
        var src = new DdaGrabSource();
        var o = new HostOptions { OutputIndex = 1, FrameRate = 60 }.Normalize();
        var p = src.Candidates(VideoCodec.H264)[0];
        var run = FfmpegCommand.Build(src, p, o, probe: false);
        var probe = FfmpegCommand.Build(src, p, o, probe: true);
        Assert.Contains("ddagrab=output_idx=1:framerate=60:dup_frames=0:draw_mouse=1", run);
        Assert.Contains("ddagrab=output_idx=1:framerate=30:dup_frames=1:draw_mouse=1", probe);
        Assert.Contains("-frames:v", probe);
        Assert.DoesNotContain("-frames:v", run);
        Assert.Equal("pipe:1", run[^1]);
        Assert.Equal("flv", run[^2]);
        Assert.Equal("60", run[run.IndexOf("-g") + 1]);   // GOP = 1 s
        Assert.Equal("0", run[run.IndexOf("-bf") + 1]);
        Assert.Contains("-zerolatency", run);
    }

    [Fact]
    public void EncoderPriorityOrder()
    {
        var src = new DdaGrabSource();
        Assert.Equal(new[] { "hevc_nvenc", "hevc_nvenc/dl", "hevc_amf", "hevc_amf/dl", "hevc_qsv", "hevc_qsv/dl" },
            src.Candidates(VideoCodec.Hevc).Select(c => c.Id));
        Assert.Equal(new[] { "h264_nvenc", "h264_nvenc/dl", "h264_amf", "h264_amf/dl", "h264_qsv", "h264_qsv/dl", "libx264", "libopenh264" },
            src.Candidates(VideoCodec.H264).Select(c => c.Id));
    }

    [Fact]
    public void EncoderArgsOverride()
    {
        var src = new DdaGrabSource();
        var o = new HostOptions { EncoderArgs = new() { ["h264_nvenc"] = "-preset p1 -rc cbr -b:v \"25M\"" } }.Normalize();
        var args = FfmpegCommand.Build(src, src.Candidates(VideoCodec.H264)[0], o, false);
        Assert.Contains("p1", args);
        Assert.Contains("25M", args);
        Assert.DoesNotContain("ull", args);
    }

    [Fact]
    public void SplitArgsHonoursQuotes() =>
        Assert.Equal(new[] { "-a", "b c", "-d", "" }, EncoderTuning.SplitArgs("  -a \"b c\"  -d \"\" "));
}

public class NetworkTests
{
    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("192.168.1.20", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.20.0.1", true)]
    [InlineData("169.254.10.2", true)]
    [InlineData("100.100.1.1", true)]
    [InlineData("::ffff:192.168.0.2", true)]
    [InlineData("fe80::1", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("172.32.0.1", false)]
    [InlineData("2001:4860::8888", false)]
    public void LanAddressFilter(string ip, bool expected) => Assert.Equal(expected, NetworkInfo.IsLanAddress(IPAddress.Parse(ip)));
}

public class CertificateTests
{
    private static bool ChainsTo(X509Certificate2 leaf, X509Certificate2 ca)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(ca);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.ApplicationPolicy.Add(new System.Security.Cryptography.Oid("1.3.6.1.5.5.7.3.1"));
        return chain.Build(leaf);
    }

    [Fact]
    public void IssuesTrustedServerCertAndReissuesOnNewIp()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var m = new CertificateManager(dir, NullLogger.Instance);
        m.Initialize(new[] { "localhost", "pc" }, new[] { IPAddress.Parse("192.168.0.5") });
        var first = m.Current;
        Assert.True(first.HasPrivateKey);
        Assert.True(ChainsTo(first, m.Ca));
        Assert.True(first.NotAfter - first.NotBefore <= TimeSpan.FromDays(398)); // iOS limit
        Assert.True(first.MatchesHostname("192.168.0.5"));

        Assert.False(m.EnsureServerCertificate(new[] { "localhost", "pc" }, new[] { IPAddress.Parse("192.168.0.5") }));
        Assert.True(m.EnsureServerCertificate(new[] { "localhost", "pc" }, new[] { IPAddress.Parse("169.254.3.4") }));
        Assert.True(m.Current.MatchesHostname("169.254.3.4"));
        Assert.True(m.Current.MatchesHostname("192.168.0.5")); // old address still covered

        // Reload from disk: same CA, no re-issue needed.
        var caThumb = m.Ca.Thumbprint;
        var m2 = new CertificateManager(dir, NullLogger.Instance);
        m2.Initialize(new[] { "localhost", "pc" }, new[] { IPAddress.Parse("169.254.3.4") });
        Assert.Equal(caThumb, m2.Ca.Thumbprint);
        Assert.Equal(m.Current.Thumbprint, m2.Current.Thumbprint);
        Assert.True(File.Exists(Path.Combine(dir, "ca.crt")));
    }
}

public class CaptureUnavailableTests
{
    [Theory]
    [InlineData("[Parsed_ddagrab_0 @ 000001b824a07000] Desktop duplication access denied", true)]
    [InlineData("[Parsed_ddagrab_0 @ 000002177b1d5e00] AcquireNextFrame failed: 887a0026", true)]
    [InlineData("[Parsed_ddagrab_0 @ 00000201d2667740] DDA ReleaseFrame failed!", true)]
    [InlineData("[hevc_nvenc @ 0000] OpenEncodeSessionEx failed: unsupported device (2): (no details)", false)]
    [InlineData("Unrecognized option 'tune'.", false)]
    public void ClassifiesDdaErrors(string stderr, bool expected) =>
        Assert.Equal(expected, ((ICaptureSource)new DdaGrabSource()).IsCaptureUnavailable(stderr));

    /// <summary>
    /// Lock screen: the probe fails with "access denied". The selector must stop after the first candidate,
    /// record no failure, and report capture-unavailable (previously it marked every encoder as failed and
    /// fell back from HEVC to H.264).
    /// </summary>
    [Fact]
    public async Task LockScreenDoesNotBlameEncoders()
    {
        if (OperatingSystem.IsWindows()) return; // uses a shell script as fake ffmpeg
        var dir = Directory.CreateTempSubdirectory().FullName;
        var calls = Path.Combine(dir, "calls");
        var fake = Path.Combine(dir, "ffmpeg");
        File.WriteAllText(fake, $"#!/bin/sh\necho x >> '{calls}'\necho '[Parsed_ddagrab_0 @ 0001] Desktop duplication access denied' >&2\nexit 1\n");
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var src = new DdaGrabSource();
        var sel = new EncoderSelector(src, new HostOptions().Normalize(), NullLogger.Instance)
        {
            Ffmpeg = new FfmpegInfo { Path = fake, Encoders = src.Candidates(VideoCodec.Hevc).Concat(src.Candidates(VideoCodec.H264)).Select(c => c.EncoderName).ToHashSet() },
        };
        var picked = await sel.SelectAsync(VideoCodec.Hevc, CancellationToken.None);
        Assert.Null(picked);
        Assert.True(sel.LastSelectCaptureUnavailable);
        Assert.Contains("access denied", sel.LastCaptureUnavailableMessage);
        Assert.Empty(sel.Results);
        Assert.Single(File.ReadAllLines(calls)); // stopped after the first probe
    }
}
