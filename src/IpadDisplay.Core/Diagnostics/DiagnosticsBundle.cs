using System.IO.Compression;
using System.Text;
using System.Text.Json;
using IpadDisplay.Core.Streaming;
using IpadDisplay.Core.Web;

namespace IpadDisplay.Core.Diagnostics;

/// <summary>
/// Packs everything needed to debug a problem into one zip: recent logs, config, live status, ffmpeg info,
/// encoder probe results, network addresses and any host-specific info (e.g. monitors on Windows).
/// </summary>
public static class DiagnosticsBundle
{
    public const int MaxExtraFileBytes = 1024 * 1024;

    /// <param name="files">Extra files to copy into the zip: entry name -> path. Missing files are skipped and
    /// big ones are cut to their last <see cref="MaxExtraFileBytes"/> bytes (logs grow at the end).</param>
    public static string Create(HostRuntime rt, string outputDir, IDictionary<string, string>? extra = null,
        IDictionary<string, string>? files = null)
    {
        Directory.CreateDirectory(outputDir);
        var zipPath = Path.Combine(outputDir, $"ipad-display-diag-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);

        var cutoff = DateTime.Now.AddDays(-3);
        foreach (var f in Directory.EnumerateFiles(rt.Paths.LogDir, "*.log"))
        {
            if (File.GetLastWriteTime(f) < cutoff) continue;
            var entry = zip.CreateEntry("logs/" + Path.GetFileName(f), CompressionLevel.Optimal);
            using var src = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var dst = entry.Open();
            src.CopyTo(dst);
        }

        AddText(zip, "config.json", File.Exists(rt.Paths.ConfigFile) ? File.ReadAllText(rt.Paths.ConfigFile) : rt.Options.ToJson());
        AddText(zip, "status.json", JsonSerializer.Serialize(rt.GetStatus(), new JsonSerializerOptions(Protocol.Json) { WriteIndented = true }));

        var sb = new StringBuilder();
        sb.AppendLine($"host version: {HostRuntime.Version}");
        sb.AppendLine($"web build id: {rt.Assets.BuildId}");
        sb.AppendLine($"os: {Environment.OSVersion} ({(Environment.Is64BitOperatingSystem ? "64" : "32")}-bit)");
        sb.AppendLine($".NET: {Environment.Version}");
        sb.AppendLine($"machine: {Environment.MachineName}, cpus: {Environment.ProcessorCount}");
        sb.AppendLine($"data dir: {rt.Paths.DataDir}");
        sb.AppendLine($"capture source: {rt.Source.Description}");
        sb.AppendLine($"ffmpeg: {rt.Ffmpeg?.Path ?? "(not found)"}");
        sb.AppendLine($"ffmpeg version: {rt.Ffmpeg?.VersionLine}");
        sb.AppendLine($"ffmpeg problem: {rt.FfmpegProblem ?? "-"}");
        sb.AppendLine($"ca fingerprint (sha256): {rt.Certificates.CaFingerprintSha256}");
        sb.AppendLine($"server certificate names: {string.Join(", ", rt.Certificates.ServerNames)}");
        sb.AppendLine("network:");
        foreach (var a in NetworkInfo.LocalIPv4()) sb.AppendLine($"  {a.Address}  {a.InterfaceName} ({a.InterfaceType}, {a.Description}){(a.HasGateway ? " gateway" : "")} rank {NetworkInfo.Rank(a)}");
        sb.AppendLine("encoder probes:");
        foreach (var r in rt.Selector.Results) sb.AppendLine($"  {(r.Ok ? "OK  " : "FAIL")} {r.ProfileId} ({r.Took.TotalMilliseconds:0} ms) {r.Message.Replace("\n", " | ")}");
        if (extra != null)
        {
            foreach (var kv in extra)
            {
                sb.AppendLine($"{kv.Key}:");
                sb.AppendLine("  " + kv.Value.Replace("\n", "\n  "));
            }
        }
        AddText(zip, "system.txt", sb.ToString());

        if (files != null)
        {
            foreach (var (name, path) in files)
            {
                try
                {
                    if (!File.Exists(path)) continue;
                    using var src = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    if (src.Length > MaxExtraFileBytes) src.Seek(-MaxExtraFileBytes, SeekOrigin.End);
                    using var dst = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
                    src.CopyTo(dst);
                }
                catch (Exception ex)
                {
                    AddText(zip, name + ".error.txt", ex.Message);
                }
            }
        }
        return zipPath;
    }

    private static void AddText(ZipArchive zip, string name, string text)
    {
        var e = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var w = new StreamWriter(e.Open(), new UTF8Encoding(false));
        w.Write(text);
    }
}
