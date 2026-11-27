using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace IpadDisplay.Core.Certificates;

/// <summary>
/// Local certificate authority + server certificate.
/// WebCodecs needs a secure context, so the iPad must open the client over HTTPS with a certificate it trusts.
/// The CA is created once (10 years) and installed on the iPad as a profile; server certificates are re-issued
/// automatically whenever the PC's IP addresses change, and stay within iOS limits (RSA 2048, SHA-256, SAN,
/// serverAuth EKU, validity &lt;= 397 days).
/// </summary>
public sealed class CertificateManager
{
    private readonly string _dir;
    private readonly ILogger _log;
    private readonly object _lock = new();
    private X509Certificate2? _ca;
    private volatile X509Certificate2? _server;
    private string[] _serverNames = Array.Empty<string>();

    public CertificateManager(string dir, ILogger log)
    {
        _dir = dir;
        _log = log;
        Directory.CreateDirectory(dir);
    }

    private string CaPfx => Path.Combine(_dir, "ca.pfx");
    private string CaCrt => Path.Combine(_dir, "ca.crt");
    private string ServerPfx => Path.Combine(_dir, "server.pfx");
    private string ServerMeta => Path.Combine(_dir, "server.json");

    public X509Certificate2 Ca => _ca ?? throw new InvalidOperationException("CA not initialized");

    /// <summary>The certificate Kestrel presents. Swapped atomically when re-issued.</summary>
    public X509Certificate2 Current => _server ?? throw new InvalidOperationException("Server certificate not initialized");

    public byte[] CaDer => Ca.Export(X509ContentType.Cert);

    public string CaFingerprintSha256 => Convert.ToHexString(SHA256.HashData(CaDer)).ToUpperInvariant();

    public IReadOnlyList<string> ServerNames => _serverNames;

    public void Initialize(IEnumerable<string> dnsNames, IEnumerable<IPAddress> ips)
    {
        lock (_lock)
        {
            _ca = LoadOrCreateCa();
            EnsureServerCertificateLocked(dnsNames, ips);
        }
    }

    /// <summary>Re-issues the server certificate if the set of names/IPs is not covered any more. Cheap when unchanged.</summary>
    public bool EnsureServerCertificate(IEnumerable<string> dnsNames, IEnumerable<IPAddress> ips)
    {
        lock (_lock) return EnsureServerCertificateLocked(dnsNames, ips);
    }

    private bool EnsureServerCertificateLocked(IEnumerable<string> dnsNames, IEnumerable<IPAddress> ips)
    {
        var names = dnsNames.Select(n => n.ToLowerInvariant()).Distinct().OrderBy(n => n, StringComparer.Ordinal).ToArray();
        var ipList = ips.Select(i => i.ToString()).Distinct().OrderBy(i => i, StringComparer.Ordinal).ToArray();
        var wanted = names.Concat(ipList).ToArray();

        if (_server == null && File.Exists(ServerPfx) && File.Exists(ServerMeta))
        {
            try
            {
                var meta = JsonSerializer.Deserialize<ServerMetaData>(File.ReadAllText(ServerMeta));
                var cert = LoadPfx(ServerPfx);
                if (meta != null && meta.CaThumbprint == Ca.Thumbprint && cert.NotAfter > DateTime.Now.AddDays(30))
                {
                    _server = cert;
                    _serverNames = meta.Names;
                }
                else
                {
                    cert.Dispose();
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning("Existing server certificate unusable, re-issuing: {Message}", ex.Message);
            }
        }

        if (_server != null && wanted.All(w => _serverNames.Contains(w)) && _server.NotAfter > DateTime.Now.AddDays(30))
            return false;

        // Keep previously covered names too, so a temporarily-down adapter does not invalidate bookmarks.
        var all = wanted.Union(_serverNames).Distinct().ToArray();
        var allNames = all.Where(a => !IPAddress.TryParse(a, out _)).ToArray();
        var allIps = all.Where(a => IPAddress.TryParse(a, out _)).Select(IPAddress.Parse).ToArray();
        var issued = IssueServerCertificate(allNames, allIps);
        File.WriteAllBytes(ServerPfx, issued.Export(X509ContentType.Pkcs12));
        File.WriteAllText(ServerMeta, JsonSerializer.Serialize(new ServerMetaData { CaThumbprint = Ca.Thumbprint, Names = all }));
        issued.Dispose();
        // Reload from PFX: on Windows SChannel cannot use ephemeral in-memory keys for TLS.
        _server = LoadPfx(ServerPfx);
        _serverNames = all;
        _log.LogInformation("Issued server certificate for: {Names} (valid until {NotAfter:yyyy-MM-dd})", string.Join(", ", all), _server.NotAfter);
        return true;
    }

    private X509Certificate2 LoadOrCreateCa()
    {
        if (File.Exists(CaPfx))
        {
            try
            {
                var existing = LoadPfx(CaPfx);
                if (existing.HasPrivateKey && existing.NotAfter > DateTime.Now.AddDays(400))
                {
                    if (!File.Exists(CaCrt)) File.WriteAllBytes(CaCrt, existing.Export(X509ContentType.Cert));
                    return existing;
                }
                _log.LogWarning("Local CA is expiring or invalid; creating a new one. The iPad will need the new CA installed.");
            }
            catch (Exception ex)
            {
                _log.LogWarning("Local CA could not be loaded ({Message}); creating a new one. The iPad will need the new CA installed.", ex.Message);
            }
        }

        using var rsa = RSA.Create(2048);
        var subject = new X500DistinguishedName($"CN=iPad Display Local CA ({Sanitize(Environment.MachineName)}), O=iPad Display");
        var req = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign | X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        var now = DateTimeOffset.UtcNow;
        using var ca = req.CreateSelfSigned(now.AddDays(-1), now.AddYears(10));
        File.WriteAllBytes(CaPfx, ca.Export(X509ContentType.Pkcs12));
        File.WriteAllBytes(CaCrt, ca.Export(X509ContentType.Cert));
        // Server certificates from an old CA are useless now.
        TryDelete(ServerPfx);
        TryDelete(ServerMeta);
        _log.LogInformation("Created local CA {Subject}", subject.Name);
        return LoadPfx(CaPfx);
    }

    private X509Certificate2 IssueServerCertificate(string[] dnsNames, IPAddress[] ips)
    {
        using var rsa = RSA.Create(2048);
        var cn = dnsNames.FirstOrDefault(n => n != "localhost") ?? "localhost";
        var req = new CertificateRequest(new X500DistinguishedName($"CN={Sanitize(cn)}, O=iPad Display"), rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        foreach (var n in dnsNames) san.AddDnsName(n);
        foreach (var ip in ips) san.AddIpAddress(ip);
        req.CertificateExtensions.Add(san.Build(false));
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        req.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(Ca, true, false));

        var now = DateTimeOffset.UtcNow;
        var notAfter = now.AddDays(397);
        if (notAfter > Ca.NotAfter) notAfter = Ca.NotAfter.AddDays(-1);
        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F; // positive
        using var signed = req.Create(Ca, now.AddDays(-1), notAfter, serial);
        return signed.CopyWithPrivateKey(rsa);
    }

    private static X509Certificate2 LoadPfx(string path)
    {
        var flags = OperatingSystem.IsWindows()
            ? X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable
            : X509KeyStorageFlags.Exportable;
        return new X509Certificate2(File.ReadAllBytes(path), (string?)null, flags);
    }

    private static string Sanitize(string s) => new(s.Where(c => char.IsLetterOrDigit(c) || c is '-' or '.' or '_').ToArray());

    private static void TryDelete(string p)
    {
        try { if (File.Exists(p)) File.Delete(p); } catch { }
    }

    private sealed class ServerMetaData
    {
        public string CaThumbprint { get; set; } = "";
        public string[] Names { get; set; } = Array.Empty<string>();
    }
}
