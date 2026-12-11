using System.Net;
using System.Text.Json;
using IpadDisplay.Core.Certificates;
using IpadDisplay.Core.Config;
using IpadDisplay.Core.Streaming;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace IpadDisplay.Core.Web;

/// <summary>
/// Kestrel with two listeners:
///  - HTTP  (default 8080): only the certificate setup page, the CA certificate and diagnostics endpoints.
///  - HTTPS (default 8443): the display client and its WebSocket (/ws).
/// </summary>
public sealed class WebServer : IAsyncDisposable
{
    private readonly HostOptions _options;
    private readonly CertificateManager _certs;
    private readonly StreamHub _hub;
    private readonly EmbeddedAssets _assets;
    private readonly ILoggerFactory _loggers;
    private readonly Func<object> _status;
    private readonly Action<string> _restart;
    private readonly ILogger _log;
    private readonly Action<JsonElement?>? _clientScreen;
    private readonly Input.InputRouter? _input;
    private readonly Input.PenRouter? _pen;
    private readonly Security.DevicePairing? _pairing;
    private readonly SetupProgress? _setup;
    private WebApplication? _app;

    public WebServer(HostOptions options, CertificateManager certs, StreamHub hub, EmbeddedAssets assets, ILoggerFactory loggers,
        Func<object> status, Action<string> restart, Action<JsonElement?>? clientScreen = null, Input.InputRouter? input = null, Input.PenRouter? pen = null,
        Security.DevicePairing? pairing = null, SetupProgress? setup = null)
    {
        _pairing = pairing;
        _setup = setup;
        _options = options;
        _certs = certs;
        _hub = hub;
        _assets = assets;
        _loggers = loggers;
        _status = status;
        _restart = restart;
        _clientScreen = clientScreen;
        _input = input;
        _pen = pen;
        _log = loggers.CreateLogger("WebServer");
    }

    public async Task StartAsync(CancellationToken ct)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.Services.AddRoutingCore();
        builder.WebHost.UseKestrelCore();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = 1024 * 1024;
            k.ListenAnyIP(_options.HttpPort, l => l.Protocols = HttpProtocols.Http1);
            k.ListenAnyIP(_options.HttpsPort, l =>
            {
                l.Protocols = HttpProtocols.Http1;
                l.UseHttps(h => h.ServerCertificateSelector = (_, _) => _certs.Current);
            });
        });
        // Kestrel internal logs (bind failures, TLS handshake errors) go to our log at Warning+.
        builder.Services.AddSingleton<ILoggerFactory>(_loggers);
        // The default ConsoleLifetime would catch Ctrl+C/SIGTERM and stop only the web server while the rest of
        // the app keeps running. The owning app (tray / dev server) decides when everything shuts down.
        builder.Services.AddSingleton<Microsoft.Extensions.Hosting.IHostLifetime, OwnerControlledLifetime>();

        var app = builder.Build();
        var ws = new WebSocketHandler(_hub, _options, _assets.BuildId, _loggers, _clientScreen, _input, _pen, _pairing);

        app.Use(async (ctx, next) =>
        {
            var ip = ctx.Connection.RemoteIpAddress;
            if (_options.LanOnly && !NetworkInfo.IsLanAddress(ip))
            {
                _log.LogWarning("Rejected request from non-LAN address {Ip} {Path}", ip, ctx.Request.Path);
                ctx.Response.StatusCode = 403;
                return;
            }
            try
            {
                await next();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning(ex, "Request {Path} failed", ctx.Request.Path);
                if (!ctx.Response.HasStarted) ctx.Response.StatusCode = 500;
            }
        });
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(5) });

        app.Run(async ctx =>
        {
            var path = ctx.Request.Path.Value ?? "/";
            var https = ctx.Request.IsHttps;
            var method = ctx.Request.Method;

            var remote = ctx.Connection.RemoteIpAddress;
            var fromIpad = remote != null && !NetworkInfo.IsLoopback(remote);
            if (path == "/ws")
            {
                if (!https) { ctx.Response.StatusCode = 400; return; }
                if (fromIpad) _setup?.Report(remote!.MapToIPv4().ToString(), SetupProgress.Step.DisplayOpened);
                await ws.HandleAsync(ctx);
                return;
            }
            switch (path)
            {
                case "/":
                    if (!https) { ctx.Response.Redirect("/setup"); return; }
                    await ServeAsset(ctx, "/index.html");
                    return;
                case "/setup":
                case "/setup/":
                    if (fromIpad) _setup?.Report(remote!.MapToIPv4().ToString(), SetupProgress.Step.SetupPageOpened);
                    await ServeAsset(ctx, "/setup.html");
                    return;
                case "/ca.crt":
                    ctx.Response.ContentType = "application/x-x509-ca-cert";
                    ctx.Response.Headers.ContentDisposition = "attachment; filename=\"iPadDisplay-LocalCA.crt\"";
                    await ctx.Response.Body.WriteAsync(_certs.CaDer);
                    return;
                case "/api/ping":
                    // Reached over HTTPS from the iPad's setup page = the certificate is installed and trusted.
                    if (https && fromIpad) _setup?.Report(remote!.MapToIPv4().ToString(), SetupProgress.Step.CertificateTrusted);
                    ctx.Response.Headers.AccessControlAllowOrigin = "*";
                    await WriteJson(ctx, new { ok = true, https });
                    return;
                case "/api/info":
                    await WriteJson(ctx, new
                    {
                        httpPort = _options.HttpPort,
                        httpsPort = _options.HttpsPort,
                        caFingerprint = _certs.CaFingerprintSha256,
                        caSubject = _certs.Ca.Subject,
                        certificateNames = _certs.ServerNames,
                        addresses = NetworkInfo.LocalIPv4().Select(a => new { ip = a.Address.ToString(), iface = a.InterfaceName, type = a.InterfaceType }),
                        buildId = _assets.BuildId,
                    });
                    return;
                case "/api/status":
                    // Lists connected iPads and approved devices: this PC only.
                    if (!NetworkInfo.IsLoopback(ctx.Connection.RemoteIpAddress)) { ctx.Response.StatusCode = 403; return; }
                    await WriteJson(ctx, _status());
                    return;
                case "/api/pairing":
                    if (!NetworkInfo.IsLoopback(ctx.Connection.RemoteIpAddress) || _pairing == null) { ctx.Response.StatusCode = 403; return; }
                    await WriteJson(ctx, PairingState());
                    return;
                case "/api/pairing/approve":
                case "/api/pairing/deny":
                case "/api/pairing/revoke":
                {
                    if (method != "POST" || !IsLocalCommand(ctx) || _pairing == null) { ctx.Response.StatusCode = 403; return; }
                    var dev = ctx.Request.Query["id"].ToString();
                    var ok = path switch
                    {
                        "/api/pairing/approve" => _pairing.Approve(dev),
                        "/api/pairing/deny" => _pairing.Deny(dev),
                        _ => _pairing.Revoke(dev),
                    };
                    ctx.Response.StatusCode = ok ? 200 : 404;
                    await WriteJson(ctx, new { ok });
                    return;
                }
                case "/api/restart":
                    if (method != "POST" || !IsLocalCommand(ctx)) { ctx.Response.StatusCode = 403; return; }
                    _restart("HTTP /api/restart");
                    await WriteJson(ctx, new { ok = true });
                    return;
                case "/api/log":
                    if (method != "POST") { ctx.Response.StatusCode = 405; return; }
                    await HandleLogPost(ctx);
                    return;
            }
            if (method is "GET" or "HEAD" && _assets.TryGet(path, out _))
            {
                await ServeAsset(ctx, path);
                return;
            }
            ctx.Response.StatusCode = 404;
        });

        try
        {
            await app.StartAsync(ct);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException(
                $"Could not listen on ports {_options.HttpPort}/{_options.HttpsPort} (already in use by another program or a second instance?). {ex.Message}", ex);
        }
        _app = app;
        _log.LogInformation("Listening on http://*:{Http} (setup) and https://*:{Https} (display)", _options.HttpPort, _options.HttpsPort);
    }

    /// <summary>
    /// Commands that change state: loopback only, and with a custom header so a web page open in a browser on this
    /// PC cannot trigger them (a cross-site request with a custom header needs a CORS preflight, which we never allow).
    /// </summary>
    private static bool IsLocalCommand(HttpContext ctx) =>
        NetworkInfo.IsLoopback(ctx.Connection.RemoteIpAddress)
        && ctx.Request.Headers["X-Ipad-Display"] == "1"
        && string.IsNullOrEmpty(ctx.Request.Headers.Origin);

    private object PairingState() => new
    {
        required = _pairing!.Required,
        pending = _pairing.Pending.Select(p => new { id = p.DeviceId, name = p.Name, address = p.Address, code = p.DisplayCode, expiresAt = p.ExpiresAt }),
        devices = _pairing.Devices.Select(d => new { id = d.Id, name = d.Name, approvedAt = d.ApprovedAt, lastSeenAt = d.LastSeenAt, lastAddress = d.LastAddress }),
    };

    private async Task ServeAsset(HttpContext ctx, string path)
    {
        if (!_assets.TryGet(path, out var a))
        {
            ctx.Response.StatusCode = 404;
            return;
        }
        ctx.Response.ContentType = a.ContentType;
        // HTML/JS must never be stale on the iPad (home-screen apps cache aggressively).
        ctx.Response.Headers.CacheControl = a.Immutable ? "public, max-age=86400" : "no-cache, no-store, must-revalidate";
        ctx.Response.ContentLength = a.Content.Length;
        if (ctx.Request.Method != "HEAD") await ctx.Response.Body.WriteAsync(a.Content);
    }

    private static async Task WriteJson(HttpContext ctx, object o)
    {
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.Headers.CacheControl = "no-store";
        await JsonSerializer.SerializeAsync(ctx.Response.Body, o, o.GetType(), Protocol.Json);
    }

    /// <summary>Fallback log upload from the client when the WebSocket is down (POST JSON array of {level,msg}).</summary>
    private async Task HandleLogPost(HttpContext ctx)
    {
        try
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
            var log = _loggers.CreateLogger($"Client {ctx.Connection.RemoteIpAddress?.MapToIPv4()} (http)");
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in doc.RootElement.EnumerateArray().Take(500))
                {
                    var level = e.TryGetProperty("level", out var l) ? l.GetString() : "info";
                    var msg = e.TryGetProperty("msg", out var m) ? m.GetString() ?? "" : "";
                    if (msg.Length > 4000) msg = msg[..4000];
                    log.Log(level switch { "error" => LogLevel.Error, "warn" => LogLevel.Warning, _ => LogLevel.Information }, "{Msg}", msg);
                }
            }
            ctx.Response.StatusCode = 204;
        }
        catch (JsonException)
        {
            ctx.Response.StatusCode = 400;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_app != null)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await _app.StopAsync(cts.Token);
            }
            catch { }
            await _app.DisposeAsync();
        }
    }
}

internal sealed class OwnerControlledLifetime : Microsoft.Extensions.Hosting.IHostLifetime
{
    public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
