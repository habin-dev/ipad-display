using System.Diagnostics;
using IpadDisplay.Core.Config;
using IpadDisplay.Core.Media;
using IpadDisplay.Core.Streaming;
using Microsoft.Extensions.Logging;

namespace IpadDisplay.Core.Capture;

public enum PipelineState
{
    NoFfmpeg,
    Idle,
    Probing,
    Starting,
    Streaming,
    Backoff,
    Error,
    /// <summary>Capture temporarily impossible (lock screen, UAC prompt, mode switch); waiting, encoders untouched.</summary>
    CaptureBlocked,
}

/// <summary>
/// Keeps exactly one ffmpeg capture process alive while clients are connected.
/// - Restarts it when it exits, with exponential backoff (0.5 s .. 30 s) for repeated quick failures.
/// - Restarts immediately on request (display mode change, codec renegotiation, session unlock, tray menu).
/// - Kills it when no first frame arrives in time, when frames stall while clients watch, or when idle.
/// - Falls back to the next encoder when one keeps failing to start.
/// It never gives up: the loop only ends when the host shuts down.
/// </summary>
public sealed class PipelineSupervisor
{
    private static readonly TimeSpan FirstFrameTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    private readonly HostOptions _options;
    private readonly ICaptureSource _source;
    private readonly EncoderSelector _selector;
    private readonly StreamHub _hub;
    private readonly ILogger _log;
    private readonly ILogger _ffmpegLog;
    private readonly SemaphoreSlim _wake = new(0);
    private readonly object _runLock = new();
    private CancellationTokenSource? _runCts;
    private string? _stopReason;

    public PipelineSupervisor(HostOptions options, ICaptureSource source, EncoderSelector selector, StreamHub hub, ILogger log, ILogger ffmpegLog)
    {
        _options = options;
        _source = source;
        _selector = selector;
        _hub = hub;
        _log = log;
        _ffmpegLog = ffmpegLog;
        _hub.ClientsChanged += Wake;
        _hub.CodecRenegotiationNeeded += reason => RequestRestart("codec renegotiation: " + reason);
    }

    public FfmpegInfo? Ffmpeg { get; set; }
    public PipelineState State { get; private set; } = PipelineState.Idle;
    public string StateDetail { get; private set; } = "";
    public EncoderProfile? CurrentProfile { get; private set; }
    public int? FfmpegPid { get; private set; }
    public DateTime? StreamingSince { get; private set; }
    public int StartCount { get; private set; }

    /// <summary>When the current/last ffmpeg capture process was started (UTC).</summary>
    public DateTime? LastStartAtUtc { get; private set; }
    public string? LastError { get; private set; }
    public DateTime? LastErrorAt { get; private set; }
    public string? LastCommandLine { get; private set; }

    public void Wake()
    {
        try { _wake.Release(); } catch (SemaphoreFullException) { }
    }

    /// <summary>Stop the current ffmpeg (if any) and start a fresh one right away.</summary>
    public void RequestRestart(string reason, bool reprobeEncoders = false)
    {
        if (reprobeEncoders) _selector.Invalidate();
        lock (_runLock)
        {
            if (_runCts != null && !_runCts.IsCancellationRequested)
            {
                _log.LogInformation("Restart requested: {Reason}", reason);
                _stopReason = "restart";
                _runCts.Cancel();
            }
        }
        Wake();
    }

    private void SetState(PipelineState s, string detail = "")
    {
        State = s;
        StateDetail = detail;
    }

    private VideoCodec DecideCodec()
    {
        if (_options.Codec == "h264") return VideoCodec.H264;
        var hevcOk = _hub.AllClientsSupport(VideoCodec.Hevc);
        if (_options.Codec == "hevc" && !hevcOk) _log.LogInformation("Codec forced to HEVC but a client cannot decode it; using H.264");
        return hevcOk ? VideoCodec.Hevc : VideoCodec.H264;
    }

    private async Task WaitWakeAsync(TimeSpan timeout, CancellationToken ct)
    {
        try { await _wake.WaitAsync(timeout, ct); } catch (OperationCanceledException) { }
    }

    /// <summary>
    /// Waits while capture is impossible (lock screen etc.). Short first retry (a mode switch is over in a
    /// moment), then every few seconds; an unlock/display event wakes it immediately via RequestRestart.
    /// </summary>
    private async Task CaptureBlockedAsync(string message, CancellationToken ct)
    {
        _captureBlockedCount++;
        if (_captureBlockedCount == 1)
            _log.LogInformation("Capture unavailable (locked screen, UAC prompt or display switch); waiting. ffmpeg said: {Message}",
                message.Replace("\n", " | "));
        LastError = "화면 캡처 불가 (잠금 화면/UAC/디스플레이 전환) — 대기 중";
        LastErrorAt = DateTime.Now;
        SetState(PipelineState.CaptureBlocked, "waiting for capture (locked screen?)");
        var delay = _captureBlockedCount == 1 ? TimeSpan.FromSeconds(0.5) : TimeSpan.FromSeconds(Math.Min(5, _captureBlockedCount));
        await WaitWakeAsync(delay, ct);
    }

    private int _captureBlockedCount;

    public async Task RunAsync(CancellationToken ct)
    {
        int failures = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (Ffmpeg == null)
                {
                    SetState(PipelineState.NoFfmpeg, "ffmpeg not found");
                    await WaitWakeAsync(TimeSpan.FromSeconds(5), ct);
                    continue;
                }
                if (_hub.ClientCount == 0)
                {
                    SetState(PipelineState.Idle, "no clients");
                    await WaitWakeAsync(TimeSpan.FromSeconds(5), ct);
                    continue;
                }

                var codec = DecideCodec();
                SetState(PipelineState.Probing, $"selecting {codec} encoder");
                var profile = await _selector.SelectAsync(codec, ct);
                if (profile == null && _selector.LastSelectCaptureUnavailable)
                {
                    await CaptureBlockedAsync(_selector.LastCaptureUnavailableMessage, ct);
                    continue;
                }
                if (profile == null && codec == VideoCodec.Hevc)
                {
                    _log.LogInformation("No working HEVC encoder; falling back to H.264");
                    profile = await _selector.SelectAsync(VideoCodec.H264, ct);
                    if (profile == null && _selector.LastSelectCaptureUnavailable)
                    {
                        await CaptureBlockedAsync(_selector.LastCaptureUnavailableMessage, ct);
                        continue;
                    }
                }
                if (profile == null)
                {
                    failures++;
                    var delay = Backoff(failures);
                    LastError = "No working encoder (see probe results in the log). Is the desktop locked, or is ffmpeg missing ddagrab/encoders?";
                    LastErrorAt = DateTime.Now;
                    _log.LogError("{Error} Retrying in {Delay:0.0} s", LastError, delay.TotalSeconds);
                    SetState(PipelineState.Error, "no working encoder");
                    if (failures % 3 == 0) _selector.Invalidate(); // re-test everything, even recently failed ones
                    await WaitWakeAsync(delay, ct);
                    continue;
                }

                var result = await RunOnceAsync(profile, ct);
                _hub.StreamStopped();
                CurrentProfile = null;
                FfmpegPid = null;
                StreamingSince = null;
                if (ct.IsCancellationRequested) break;

                switch (result.Kind)
                {
                    case RunEnd.Restart:
                        failures = 0;
                        await Task.Delay(300, ct); // let DXGI release the duplication
                        continue;
                    case RunEnd.Idle:
                        failures = 0;
                        continue;
                }

                if ((result.Kind is RunEnd.Exited or RunEnd.Failed or RunEnd.StartTimeout) && _source.IsCaptureUnavailable(result.Message))
                {
                    // Lock screen / mode switch: not the encoder's fault, no failure counting, no fallback.
                    await CaptureBlockedAsync(result.Message, ct);
                    continue;
                }

                if (result.Uptime > TimeSpan.FromSeconds(30) && result.Frames > 0) failures = 0;
                failures++;
                LastError = result.Message;
                LastErrorAt = DateTime.Now;
                if (failures >= 3 && result.Frames == 0)
                {
                    _selector.MarkFailed(profile, result.Message);
                    failures = 0;
                    continue; // next encoder immediately
                }
                var wait = Backoff(failures);
                _log.LogWarning("ffmpeg stopped ({Kind}): {Message} -- restarting in {Delay:0.0} s (failure #{N})",
                    result.Kind, result.Message, wait.TotalSeconds, failures);
                SetState(PipelineState.Backoff, $"restart in {wait.TotalSeconds:0.0} s");
                await WaitWakeAsync(wait, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Supervisor bugs must not kill the host: log and keep looping.
                failures++;
                LastError = ex.Message;
                LastErrorAt = DateTime.Now;
                _log.LogError(ex, "Supervisor loop error");
                await WaitWakeAsync(Backoff(failures), ct);
            }
        }
        SetState(PipelineState.Idle, "stopped");
    }

    private static TimeSpan Backoff(int failures)
    {
        var s = 0.5 * Math.Pow(2, Math.Max(0, failures - 1));
        return TimeSpan.FromSeconds(Math.Min(MaxBackoff.TotalSeconds, s));
    }

    private enum RunEnd
    {
        Exited,
        Failed,
        Restart,
        Idle,
        Stall,
        StartTimeout,
    }

    private sealed record RunResult(RunEnd Kind, string Message, TimeSpan Uptime, long Frames);

    private async Task<RunResult> RunOnceAsync(EncoderProfile profile, CancellationToken ct)
    {
        var args = FfmpegCommand.Build(_source, profile, _options, probe: false);
        LastCommandLine = FfmpegCommand.ToDisplayString(args);
        var sw = Stopwatch.StartNew();
        long frames = 0;
        long lastFrameTicks = Stopwatch.GetTimestamp();

        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_runLock)
        {
            _stopReason = null;
            _runCts = runCts;
        }

        SetState(PipelineState.Starting, profile.Id);
        CurrentProfile = profile;
        StartCount++;
        LastStartAtUtc = DateTime.UtcNow;
        _log.LogInformation("Starting capture #{N} with {Id}: ffmpeg {Args}", StartCount, profile.Id, LastCommandLine);

        FfmpegProcess proc;
        try
        {
            proc = FfmpegProcess.Start(Ffmpeg!.Path, args, _ffmpegLog);
        }
        catch (Exception ex)
        {
            lock (_runLock) _runCts = null;
            return new RunResult(RunEnd.Failed, "could not start ffmpeg: " + ex.Message, TimeSpan.Zero, 0);
        }
        FfmpegPid = proc.Pid;

        void Stop(string reason)
        {
            lock (_runLock)
            {
                _stopReason ??= reason;
                if (!runCts.IsCancellationRequested) runCts.Cancel();
            }
        }

        var watchdog = Task.Run(async () =>
        {
            long zeroClientsSince = 0;
            long lastSummary = Stopwatch.GetTimestamp();
            while (!runCts.IsCancellationRequested)
            {
                try { await Task.Delay(500, runCts.Token); } catch (OperationCanceledException) { break; }
                var f = Interlocked.Read(ref frames);
                if (f == 0 && sw.Elapsed > FirstFrameTimeout) { Stop("start-timeout"); break; }
                var clients = _hub.ClientCount;
                if (clients == 0)
                {
                    if (zeroClientsSince == 0) zeroClientsSince = Stopwatch.GetTimestamp();
                    if (Stopwatch.GetElapsedTime(zeroClientsSince).TotalSeconds >= _options.IdleStopSeconds) { Stop("idle"); break; }
                }
                else
                {
                    zeroClientsSince = 0;
                    var sinceFrame = Stopwatch.GetElapsedTime(Interlocked.Read(ref lastFrameTicks));
                    if (_options.StallRestartSeconds > 0 && f > 0 && sinceFrame.TotalSeconds > _options.StallRestartSeconds) { Stop("stall"); break; }
                }
                if (Stopwatch.GetElapsedTime(lastSummary).TotalSeconds >= 60)
                {
                    lastSummary = Stopwatch.GetTimestamp();
                    var (fps, bps) = _hub.Rates();
                    _log.LogInformation("Streaming {Id}: {Frames} frames total, {Fps:0.#} fps, {Mbps:0.0} Mbit/s, {Clients} client(s)",
                        profile.Id, f, fps, bps / 1e6, clients);
                }
            }
        });

        RunResult result;
        try
        {
            var reader = new FlvReader(proc.Stdout);
            var resolver = new ConfigResolver();
            await foreach (var pkt in reader.ReadAsync(runCts.Token))
            {
                var ev = resolver.Process(pkt);
                if (ev.Error != null) throw new InvalidDataException(ev.Error);
                if (ev.NewConfig != null)
                {
                    _hub.PublishConfig(ev.NewConfig, profile.Id);
                    SetState(PipelineState.Streaming, $"{profile.Id} {ev.NewConfig.CodecString}");
                    StreamingSince ??= DateTime.Now;
                }
                if (ev.Frame is { } frame)
                {
                    _hub.PublishFrame(frame.IsKeyframe, frame.Data);
                    if (Interlocked.Increment(ref frames) == 1 && _captureBlockedCount > 0)
                    {
                        _log.LogInformation("Capture available again after {N} blocked attempt(s)", _captureBlockedCount);
                        _captureBlockedCount = 0;
                    }
                    Interlocked.Exchange(ref lastFrameTicks, Stopwatch.GetTimestamp());
                }
            }
            // EOF: ffmpeg exited on its own (e.g. display mode change, device lost, crash).
            var exited = await Task.WhenAny(proc.Exited, Task.Delay(3000, CancellationToken.None));
            var code = exited == proc.Exited ? proc.Exited.Result : (int?)null;
            result = new RunResult(RunEnd.Exited, $"ffmpeg exited (code {code?.ToString() ?? "?"}) {proc.StderrTail(5)}".Trim(), sw.Elapsed, frames);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            string reason;
            lock (_runLock) reason = _stopReason ?? "restart";
            result = reason switch
            {
                "idle" => new RunResult(RunEnd.Idle, "no clients", sw.Elapsed, frames),
                "stall" => new RunResult(RunEnd.Stall, $"no frames for {_options.StallRestartSeconds} s while clients connected", sw.Elapsed, frames),
                "start-timeout" => new RunResult(RunEnd.StartTimeout, $"no frame within {FirstFrameTimeout.TotalSeconds:0} s. {proc.StderrTail(5)}".Trim(), sw.Elapsed, frames),
                _ => new RunResult(RunEnd.Restart, "restart requested", sw.Elapsed, frames),
            };
        }
        catch (OperationCanceledException)
        {
            result = new RunResult(RunEnd.Restart, "shutdown", sw.Elapsed, frames);
        }
        catch (Exception ex)
        {
            result = new RunResult(RunEnd.Failed, $"{ex.Message} {proc.StderrTail(5)}".Trim(), sw.Elapsed, frames);
        }
        finally
        {
            lock (_runLock)
            {
                if (!runCts.IsCancellationRequested) runCts.Cancel();
                _runCts = null;
            }
            proc.Dispose();
            try { await watchdog; } catch { }
        }

        if (result.Kind is RunEnd.Idle)
            _log.LogInformation("Capture stopped: idle for {Sec} s with no clients", _options.IdleStopSeconds);
        else if (result.Kind is RunEnd.Restart)
            _log.LogInformation("Capture stopped for restart after {Uptime:0.0} s ({Frames} frames)", result.Uptime.TotalSeconds, result.Frames);
        return result;
    }
}
