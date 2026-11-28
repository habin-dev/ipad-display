using System.Diagnostics;
using System.Text.RegularExpressions;

namespace IpadDisplay.Core.Capture;

/// <summary>Location, version and capabilities of the ffmpeg binary in use.</summary>
public sealed class FfmpegInfo
{
    public string Path { get; init; } = "";
    public string VersionLine { get; init; } = "";
    public HashSet<string> Encoders { get; init; } = new();
    public HashSet<string> Filters { get; init; } = new();

    public static string? Locate(string configured, string dataDir)
    {
        var exe = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(configured)) candidates.Add(Environment.ExpandEnvironmentVariables(configured));
        candidates.Add(System.IO.Path.Combine(AppContext.BaseDirectory, exe));
        candidates.Add(System.IO.Path.Combine(AppContext.BaseDirectory, "ffmpeg", "bin", exe));
        candidates.Add(System.IO.Path.Combine(dataDir, "ffmpeg", "bin", exe));
        candidates.Add(System.IO.Path.Combine(dataDir, exe));
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try { candidates.Add(System.IO.Path.Combine(dir.Trim('"'), exe)); } catch { }
        }
        return candidates.FirstOrDefault(File.Exists);
    }

    public static async Task<FfmpegInfo> QueryAsync(string path, CancellationToken ct)
    {
        var version = (await RunAsync(path, "-hide_banner -version", ct)).Split('\n').FirstOrDefault()?.Trim() ?? "";
        var encodersText = await RunAsync(path, "-hide_banner -encoders", ct);
        var filtersText = await RunAsync(path, "-hide_banner -filters", ct);
        var encoders = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in Regex.Matches(encodersText, @"^\s*[VAS][\.\w]{5}\s+(\S+)", RegexOptions.Multiline)) encoders.Add(m.Groups[1].Value);
        var filters = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in Regex.Matches(filtersText, @"^\s*[\.\w]{2,3}\s+(\S+)\s+\S+->\S+", RegexOptions.Multiline)) filters.Add(m.Groups[1].Value);
        return new FfmpegInfo { Path = path, VersionLine = version, Encoders = encoders, Filters = filters };
    }

    private static async Task<string> RunAsync(string path, string args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(path, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg did not start");
        var outTask = p.StandardOutput.ReadToEndAsync(ct);
        var errTask = p.StandardError.ReadToEndAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            await p.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch { }
            throw new TimeoutException($"ffmpeg {args} did not finish in 20 s");
        }
        return (await outTask) + (await errTask);
    }
}
