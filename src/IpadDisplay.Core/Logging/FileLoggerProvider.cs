using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Logging;

namespace IpadDisplay.Core.Logging;

/// <summary>
/// Minimal dependency-free daily-rolling file logger. One file per day: host-yyyyMMdd.log.
/// Writes happen on a background thread; lines are flushed promptly so a crash loses at most ~100 ms.
/// Files are opened with FileShare.ReadWrite so they can be read/zipped while the host runs.
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly string _dir;
    private readonly int _retentionDays;
    private readonly BlockingCollection<string> _queue = new(new ConcurrentQueue<string>(), 20000);
    private readonly Thread _writer;
    private readonly bool _echoToConsole;
    private long _dropped;

    public LogLevel MinLevel { get; set; }

    public FileLoggerProvider(string dir, LogLevel minLevel, int retentionDays, bool echoToConsole)
    {
        _dir = dir;
        MinLevel = minLevel;
        _retentionDays = retentionDays;
        _echoToConsole = echoToConsole;
        Directory.CreateDirectory(dir);
        _writer = new Thread(WriterLoop) { IsBackground = true, Name = "FileLogger" };
        _writer.Start();
        CleanupOldFiles();
    }

    public string CurrentFile => Path.Combine(_dir, $"host-{DateTime.Now:yyyyMMdd}.log");

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, ShortCategory(categoryName));

    internal void Enqueue(string line)
    {
        if (!_queue.TryAdd(line)) Interlocked.Increment(ref _dropped);
    }

    private static string ShortCategory(string c)
    {
        // "IpadDisplay.Core.Capture.PipelineSupervisor" -> "PipelineSupervisor"; keeps ASP.NET categories readable.
        if (c.StartsWith("IpadDisplay.", StringComparison.Ordinal))
        {
            var i = c.LastIndexOf('.');
            return i >= 0 ? c[(i + 1)..] : c;
        }
        return c;
    }

    private void WriterLoop()
    {
        StreamWriter? w = null;
        string? openPath = null;
        var sb = new StringBuilder();
        try
        {
            while (!_queue.IsCompleted)
            {
                if (!_queue.TryTake(out var first, 500))
                {
                    w?.Flush();
                    continue;
                }
                var path = CurrentFile;
                if (path != openPath)
                {
                    w?.Dispose();
                    w = Open(path);
                    openPath = path;
                }
                sb.Clear().Append(first).Append('\n');
                while (sb.Length < 64 * 1024 && _queue.TryTake(out var more)) sb.Append(more).Append('\n');
                var dropped = Interlocked.Exchange(ref _dropped, 0);
                if (dropped > 0) sb.Append($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} WRN [FileLogger] {dropped} log lines dropped (queue full)\n");
                var text = sb.ToString();
                try
                {
                    w?.Write(text);
                    w?.Flush();
                }
                catch
                {
                    // Disk full / file locked: try to reopen next time, never crash the host for logging.
                    try { w?.Dispose(); } catch { }
                    w = null;
                    openPath = null;
                }
                if (_echoToConsole)
                {
                    try { Console.Write(text); } catch { }
                }
            }
        }
        finally
        {
            try { w?.Dispose(); } catch { }
        }
    }

    private static StreamWriter? Open(string path)
    {
        try
        {
            var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            return new StreamWriter(fs, new UTF8Encoding(false));
        }
        catch
        {
            return null;
        }
    }

    private void CleanupOldFiles()
    {
        try
        {
            var cutoff = DateTime.Now.AddDays(-_retentionDays);
            foreach (var f in Directory.EnumerateFiles(_dir, "host-*.log"))
            {
                if (File.GetLastWriteTime(f) < cutoff) File.Delete(f);
            }
        }
        catch { }
    }

    public void Dispose()
    {
        _queue.CompleteAdding();
        _writer.Join(2000);
    }

    private sealed class FileLogger(FileLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None && logLevel >= owner.MinLevel;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var lvl = logLevel switch
            {
                LogLevel.Trace => "TRC",
                LogLevel.Debug => "DBG",
                LogLevel.Information => "INF",
                LogLevel.Warning => "WRN",
                LogLevel.Error => "ERR",
                LogLevel.Critical => "CRT",
                _ => "???",
            };
            var msg = formatter(state, exception);
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {lvl} [{category}] {msg}";
            if (exception != null) line += "\n    " + exception.ToString().Replace("\n", "\n    ");
            owner.Enqueue(line);
        }
    }
}
