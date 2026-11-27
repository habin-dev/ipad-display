using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace IpadDisplay.Core.Web;

/// <summary>
/// Web client files embedded in the assembly. Text assets get "__BUILD_ID__" replaced by a hash of all assets,
/// which the page uses for cache-busting and to reload itself after the host was updated.
/// </summary>
public sealed class EmbeddedAssets
{
    public sealed record Asset(byte[] Content, string ContentType, bool Immutable);

    private readonly Dictionary<string, Asset> _assets = new(StringComparer.OrdinalIgnoreCase);

    public string BuildId { get; }

    public EmbeddedAssets(Assembly? assembly = null, string? overrideDir = null)
    {
        assembly ??= typeof(EmbeddedAssets).Assembly;
        var raw = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in assembly.GetManifestResourceNames())
        {
            var norm = name.Replace('\\', '/');
            if (!norm.StartsWith("wwwroot/", StringComparison.Ordinal)) continue;
            using var s = assembly.GetManifestResourceStream(name)!;
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            raw["/" + norm["wwwroot/".Length..]] = ms.ToArray();
        }
        // Development convenience: serve files from a folder instead (edit + reload without rebuilding).
        if (!string.IsNullOrEmpty(overrideDir) && Directory.Exists(overrideDir))
        {
            foreach (var f in Directory.EnumerateFiles(overrideDir, "*", SearchOption.AllDirectories))
                raw["/" + Path.GetRelativePath(overrideDir, f).Replace('\\', '/')] = File.ReadAllBytes(f);
        }

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var kv in raw.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            sha.AppendData(Encoding.UTF8.GetBytes(kv.Key));
            sha.AppendData(kv.Value);
        }
        BuildId = Convert.ToHexString(sha.GetHashAndReset())[..12].ToLowerInvariant();

        foreach (var (path, bytes) in raw)
        {
            var type = ContentTypeFor(path);
            var content = bytes;
            if (type.StartsWith("text/", StringComparison.Ordinal) || type.Contains("javascript") || type.Contains("json"))
                content = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("__BUILD_ID__", BuildId));
            _assets[path] = new Asset(content, type, path.EndsWith(".png", StringComparison.OrdinalIgnoreCase));
        }
    }

    public bool TryGet(string path, out Asset asset) => _assets.TryGetValue(path, out asset!);

    public IEnumerable<string> Paths => _assets.Keys;

    private static string ContentTypeFor(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".html" => "text/html; charset=utf-8",
        ".js" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".json" => "application/json; charset=utf-8",
        ".webmanifest" => "application/manifest+json; charset=utf-8",
        ".png" => "image/png",
        ".svg" => "image/svg+xml",
        ".ico" => "image/x-icon",
        _ => "application/octet-stream",
    };
}
