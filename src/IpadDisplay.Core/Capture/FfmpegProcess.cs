using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace IpadDisplay.Core.Capture;

/// <summary>
/// One ffmpeg child process with stdout exposed as a stream and stderr captured (rate-limited into the log,
/// last lines kept for error reports).
/// </summary>
public sealed class FfmpegProcess : IDisposable
{
    /// <summary>
    /// Hook invoked right after any ffmpeg process starts. The Windows host uses it to put the process into a
    /// kill-on-close job object so a crashed host never leaves an orphaned ffmpeg holding the desktop duplication.
    /// </summary>
    public static Action<Process>? ProcessStarted { get; set; }

    private readonly Process _process;
    private readonly ILogger? _stderrLog;
    private readonly Queue<string> _tail = new();
    private readonly object _tailLock = new();
    private int _linesThisSecond;
    private long _secondStart = Environment.TickCount64;
    private int _suppressed;
    private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private FfmpegProcess(Process p, ILogger? stderrLog)
    {
        _process = p;
        _stderrLog = stderrLog;
    }

    public int Pid { get; private set; }
    public Stream Stdout => _process.StandardOutput.BaseStream;
    public Task<int> Exited => _exited.Task;
    public bool HasExited
    {
        get
        {
            try { return _process.HasExited; } catch { return true; }
        }
    }

    public static FfmpegProcess Start(string ffmpegPath, IEnumerable<string> args, ILogger? stderrLog)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var fp = new FfmpegProcess(p, stderrLog);
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) fp.OnStderr(e.Data); };
        p.Exited += (_, _) =>
        {
            int code;
            try { code = p.ExitCode; } catch { code = -1; }
            fp._exited.TrySetResult(code);
        };
        if (!p.Start()) throw new InvalidOperationException("ffmpeg failed to start");
        fp.Pid = p.Id;
        try { ProcessStarted?.Invoke(p); } catch (Exception ex) { stderrLog?.LogWarning("ProcessStarted hook failed: {Message}", ex.Message); }
        try
        {
            if (OperatingSystem.IsWindows()) p.PriorityClass = ProcessPriorityClass.AboveNormal;
        }
        catch { }
        p.BeginErrorReadLine();
        return fp;
    }

    private void OnStderr(string line)
    {
        if (line.Length == 0) return;
        lock (_tailLock)
        {
            _tail.Enqueue(line);
            while (_tail.Count > 40) _tail.Dequeue();
        }
        if (_stderrLog == null) return;
        // Rate limit: a misbehaving encoder can print a warning per frame.
        var now = Environment.TickCount64;
        if (now - _secondStart >= 1000)
        {
            if (_suppressed > 0) _stderrLog.LogWarning("({Count} more ffmpeg lines suppressed)", _suppressed);
            _secondStart = now;
            _linesThisSecond = 0;
            _suppressed = 0;
        }
        if (++_linesThisSecond <= 10) _stderrLog.LogWarning("[pid {Pid}] {Line}", Pid, line);
        else _suppressed++;
    }

    /// <summary>
    /// Waits for the process to exit AND for its stderr to be fully read. The exit event can fire before the
    /// last stderr lines are delivered, and those lines decide whether a failure is the encoder's fault or a
    /// locked screen. Returns the exit code, or null if it did not finish within the timeout.
    /// </summary>
    public async Task<int?> WaitForExitAndOutputAsync(TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false); // also waits for redirected-stream EOF
            return _process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return Exited.IsCompleted ? Exited.Result : null;
        }
    }

    public string StderrTail(int lines = 15)
    {
        lock (_tailLock) return string.Join("\n", _tail.Skip(Math.Max(0, _tail.Count - lines)));
    }

    public void Kill()
    {
        try
        {
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
        }
        catch { }
    }

    public void Dispose()
    {
        Kill();
        try { _process.WaitForExit(2000); } catch { }
        try { _process.Dispose(); } catch { }
    }
}
