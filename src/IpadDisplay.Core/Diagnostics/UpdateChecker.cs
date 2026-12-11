using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace IpadDisplay.Core.Diagnostics;

/// <summary>A newer published release.</summary>
public sealed record UpdateInfo(string Version, string PageUrl, string? SetupUrl);

/// <summary>
/// Asks GitHub for the latest published release (no data about the PC is sent; GitHub sees the IP address,
/// as with any download). Only versioned releases ("v1.2.3") count; development builds never offer updates.
/// </summary>
public sealed class UpdateChecker
{
    public const string Repository = "habin-dev/ipad-display";

    private readonly ILogger _log;
    private readonly HttpClient _http;

    public UpdateChecker(ILogger log, HttpClient? http = null)
    {
        _log = log;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
    }

    /// <summary>Last result (null = up to date or unknown).</summary>
    public UpdateInfo? Available { get; private set; }

    public DateTime? LastChecked { get; private set; }

    /// <summary>Checks once. Never throws; failures (offline, private repository, rate limit) just log.</summary>
    public async Task<UpdateInfo?> CheckAsync(string currentVersion, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repository}/releases/latest");
            req.Headers.UserAgent.Add(new ProductInfoHeaderValue("IpadDisplay", Clean(currentVersion)));
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            LastChecked = DateTime.Now;
            if (!resp.IsSuccessStatusCode)
            {
                _log.LogDebug("Update check: HTTP {Status}", (int)resp.StatusCode);
                return null;
            }
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            Available = Parse(json, currentVersion);
            if (Available != null) _log.LogInformation("Update available: {Version} ({Url})", Available.Version, Available.PageUrl);
            return Available;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogDebug("Update check failed: {Message}", ex.Message);
            return null;
        }
    }

    /// <summary>Reads a GitHub "release" object; returns it when it is newer than <paramref name="currentVersion"/>.</summary>
    public static UpdateInfo? Parse(string releaseJson, string currentVersion)
    {
        using var doc = JsonDocument.Parse(releaseJson);
        var root = doc.RootElement;
        if (root.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True) return null;
        if (root.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True) return null;
        var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
        if (!TryParse(tag, out var latest) || !TryParse(currentVersion, out var current) || latest <= current) return null;
        var page = root.TryGetProperty("html_url", out var h) ? h.GetString() ?? "" : "";
        string? setup = null;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in assets.EnumerateArray())
            {
                var name = a.TryGetProperty("name", out var n) ? n.GetString() : null;
                if (string.Equals(name, "IpadDisplaySetup.exe", StringComparison.OrdinalIgnoreCase))
                    setup = a.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
            }
        }
        // Only ever send the user to this project's GitHub pages.
        var prefix = $"https://github.com/{Repository}/";
        if (!page.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) page = prefix + "releases/latest";
        if (setup != null && !setup.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) setup = null;
        return new UpdateInfo(latest.ToString(3), page, setup);
    }

    /// <summary>"v1.2.3", "1.2.3", "1.2.3+commit" or "1.2.3-beta" -> 1.2.3.</summary>
    public static bool TryParse(string? s, out Version version)
    {
        version = new Version(0, 0, 0);
        var c = Clean(s);
        if (!System.Version.TryParse(c, out var v)) return false;
        version = new Version(v.Major, v.Minor, Math.Max(0, v.Build));
        return true;
    }

    private static string Clean(string? s)
    {
        s = (s ?? "").Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        var cut = s.IndexOfAny(new[] { '+', '-', ' ' });
        return cut >= 0 ? s[..cut] : s;
    }
}
