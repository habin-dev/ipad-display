using System.Diagnostics;
using IpadDisplay.Core.Config;
using IpadDisplay.Core.Media;
using Microsoft.Extensions.Logging;

namespace IpadDisplay.Core.Capture;

public sealed record ProbeResult(string ProfileId, bool Ok, string Message, DateTime At, TimeSpan Took, bool CaptureUnavailable = false);

/// <summary>
/// Picks the first working encoder in priority order (NVENC -> AMF -> QSV -> x264/OpenH264) by actually running a short
/// capture+encode and checking that a decodable stream comes out. Results are cached; failures expire after a
/// while so a transient GPU problem does not pin the host to the CPU encoder forever.
/// </summary>
public sealed class EncoderSelector
{
    private static readonly TimeSpan FailureExpiry = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(20);

    private readonly ICaptureSource _source;
    private readonly HostOptions _options;
    private readonly ILogger _log;
    private readonly Dictionary<string, ProbeResult> _results = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    public EncoderSelector(ICaptureSource source, HostOptions options, ILogger log)
    {
        _source = source;
        _options = options;
        _log = log;
    }

    public FfmpegInfo? Ffmpeg { get; set; }

    /// <summary>
    /// Set by the last <see cref="SelectAsync"/>: it returned null because capture itself was unavailable
    /// (e.g. lock screen), not because encoders failed. No encoder was marked as failed in that case.
    /// </summary>
    public bool LastSelectCaptureUnavailable { get; private set; }

    /// <summary>Error output of the probe that found capture unavailable.</summary>
    public string LastCaptureUnavailableMessage { get; private set; } = "";

    public IReadOnlyList<ProbeResult> Results
    {
        get { lock (_results) return _results.Values.OrderBy(r => r.At).ToList(); }
    }

    public IEnumerable<EncoderProfile> CandidatesFor(VideoCodec codec)
    {
        var all = _source.Candidates(codec);
        IEnumerable<EncoderProfile> list = all;
        if (Ffmpeg != null) list = list.Where(p => Ffmpeg.Encoders.Contains(p.EncoderName));
        if (!string.Equals(_options.Encoder, "auto", StringComparison.OrdinalIgnoreCase))
        {
            var forced = list.Where(p => string.Equals(p.EncoderName, _options.Encoder, StringComparison.OrdinalIgnoreCase)).ToList();
            if (forced.Count > 0) return forced;
        }
        return list;
    }

    public async Task<EncoderProfile?> SelectAsync(VideoCodec codec, CancellationToken ct)
    {
        LastSelectCaptureUnavailable = false;
        if (Ffmpeg == null) return null;
        await _gate.WaitAsync(ct);
        try
        {
            foreach (var p in CandidatesFor(codec))
            {
                ProbeResult? prev;
                lock (_results) _results.TryGetValue(p.Id, out prev);
                if (prev != null)
                {
                    if (prev.Ok) return p;
                    if (DateTime.UtcNow - prev.At < FailureExpiry) continue;
                }
                var r = await ProbeAsync(p, ct);
                if (r.CaptureUnavailable)
                {
                    // Not this encoder's fault, and every other encoder would fail the same way: stop here
                    // without recording anything, so the preferred encoder is used as soon as capture works.
                    LastSelectCaptureUnavailable = true;
                    LastCaptureUnavailableMessage = r.Message;
                    return null;
                }
                lock (_results) _results[p.Id] = r;
                if (r.Ok) return p;
            }
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Marks an encoder as failed (e.g. it kept crashing at runtime) so the next selection moves on.</summary>
    public void MarkFailed(EncoderProfile p, string reason)
    {
        lock (_results) _results[p.Id] = new ProbeResult(p.Id, false, "runtime: " + reason, DateTime.UtcNow, TimeSpan.Zero);
        _log.LogWarning("Encoder {Id} marked as failed: {Reason}", p.Id, reason);
    }

    /// <summary>Forget everything (e.g. after display/driver changes) so all encoders are re-tested in order.</summary>
    public void Invalidate()
    {
        lock (_results) _results.Clear();
    }

    private async Task<ProbeResult> ProbeAsync(EncoderProfile p, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var args = FfmpegCommand.Build(_source, p, _options, probe: true);
        _log.LogInformation("Probing encoder {Id}: ffmpeg {Args}", p.Id, FfmpegCommand.ToDisplayString(args));
        FfmpegProcess? proc = null;
        try
        {
            proc = FfmpegProcess.Start(Ffmpeg!.Path, args, null);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ProbeTimeout);
            var reader = new FlvReader(proc.Stdout);
            var resolver = new ConfigResolver();
            bool gotKey = false;
            await foreach (var pkt in reader.ReadAsync(timeout.Token))
            {
                var ev = resolver.Process(pkt);
                if (ev.Error != null) throw new InvalidDataException(ev.Error);
                if (ev.Frame != null && ev.Frame.Value.IsKeyframe && resolver.Config != null)
                {
                    gotKey = true;
                    break;
                }
            }
            if (!gotKey || resolver.Config == null)
            {
                await proc.WaitForExitAndOutputAsync(TimeSpan.FromSeconds(2));
                var tail = proc.StderrTail(6);
                return Fail(p, sw, string.IsNullOrWhiteSpace(tail) ? "no keyframe produced" : tail);
            }
            if (resolver.Config.Codec != p.Codec) return Fail(p, sw, $"stream codec {resolver.Config.Codec} != expected {p.Codec}");
            var ok = new ProbeResult(p.Id, true, resolver.Config.CodecString, DateTime.UtcNow, sw.Elapsed);
            _log.LogInformation("Encoder {Id} works ({Codec}, {Ms} ms)", p.Id, resolver.Config.CodecString, (int)sw.ElapsedMilliseconds);
            return ok;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Fail(p, sw, $"timed out after {ProbeTimeout.TotalSeconds:0} s. " + proc?.StderrTail(6));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (proc != null) await proc.WaitForExitAndOutputAsync(TimeSpan.FromSeconds(1));
            return Fail(p, sw, ex.Message + " " + proc?.StderrTail(6));
        }
        finally
        {
            proc?.Dispose();
        }
    }

    private ProbeResult Fail(EncoderProfile p, Stopwatch sw, string msg)
    {
        msg = msg.Trim();
        if (_source.IsCaptureUnavailable(msg))
        {
            _log.LogDebug("Probe {Id}: capture unavailable ({Message})", p.Id, msg.Replace("\n", " | "));
            return new ProbeResult(p.Id, false, msg, DateTime.UtcNow, sw.Elapsed, CaptureUnavailable: true);
        }
        _log.LogInformation("Encoder {Id} not usable: {Message}", p.Id, msg.Replace("\n", " | "));
        return new ProbeResult(p.Id, false, msg, DateTime.UtcNow, sw.Elapsed);
    }
}

/// <summary>
/// Turns FLV packets into (config, frame) events. Handles the case where an encoder emits no global header by
/// building avcC from in-band SPS/PPS on the first keyframe (H.264 only; HEVC without hvcC is rejected so the
/// supervisor falls back to H.264).
/// </summary>
public sealed class ConfigResolver
{
    public VideoConfig? Config { get; private set; }

    public readonly record struct Event(VideoConfig? NewConfig, FlvVideoPacket? Frame, string? Error);

    public Event Process(FlvVideoPacket pkt)
    {
        switch (pkt.Kind)
        {
            case FlvPacketKind.SequenceHeader:
                if (pkt.Data.Length == 0) return default; // empty header: wait for in-band parameter sets
                try
                {
                    var cfg = pkt.Codec == VideoCodec.H264 ? VideoConfig.FromAvcC(pkt.Data) : VideoConfig.FromHvcC(pkt.Data);
                    if (Config != null && Config.Description.AsSpan().SequenceEqual(cfg.Description)) return default;
                    Config = cfg;
                    return new Event(cfg, null, null);
                }
                catch (FormatException ex)
                {
                    if (pkt.Codec == VideoCodec.H264) return default; // try the in-band fallback
                    return new Event(null, null, ex.Message);
                }
            case FlvPacketKind.Frame:
                if (Config == null)
                {
                    if (pkt.Codec == VideoCodec.Hevc) return new Event(null, null, "HEVC stream without hvcC sequence header");
                    if (!pkt.IsKeyframe) return default;
                    var avcC = VideoConfig.BuildAvcCFromNalus(VideoConfig.SplitNalus(pkt.Data, 4));
                    if (avcC == null) return default;
                    Config = VideoConfig.FromAvcC(avcC);
                    return new Event(Config, pkt, null);
                }
                return new Event(null, pkt, null);
            default:
                return default;
        }
    }
}
