using System.Buffers;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using IpadDisplay.Core.Config;
using IpadDisplay.Core.Security;
using IpadDisplay.Core.Streaming;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace IpadDisplay.Core.Web;

internal sealed class WebSocketSink : IMessageSink
{
    private readonly WebSocket _ws;
    public WebSocketSink(WebSocket ws) => _ws = ws;

    public Task SendAsync(ReadOnlyMemory<byte> data, bool text, CancellationToken ct) =>
        _ws.SendAsync(data, text ? WebSocketMessageType.Text : WebSocketMessageType.Binary, true, ct).AsTask();

    public void Abort()
    {
        try { _ws.Abort(); } catch { }
    }
}

/// <summary>
/// Accepts the client WebSocket, runs its receive loop and send loop, and wires it to the hub.
/// With device approval on, a connection only gets video and may only send input once its device is approved.
/// </summary>
internal sealed class WebSocketHandler
{
    /// <summary>Per-connection state used by the control handler.</summary>
    private sealed class Connection
    {
        public required ClientSession Session { get; init; }
        public required ILogger Log { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public required string Address { get; init; }
        public bool Authorized;
        public bool PairingStarted;
        public DateTime LastStatsLog = DateTime.MinValue;
    }

    private readonly DevicePairing? _pairing;
    private readonly ConcurrentDictionary<string, Connection> _connections = new();

    private static readonly TimeSpan ReceiveTimeout = TimeSpan.FromSeconds(15);
    private static int _nextId;

    private readonly StreamHub _hub;
    private readonly HostOptions _options;
    private readonly string _buildId;
    private readonly ILogger _log;
    private readonly ILoggerFactory _loggers;

    private readonly Action<JsonElement?>? _clientScreen;

    private readonly Input.InputRouter? _input;
    private readonly Input.PenRouter? _pen;

    public WebSocketHandler(StreamHub hub, HostOptions options, string buildId, ILoggerFactory loggers, Action<JsonElement?>? clientScreen = null,
        Input.InputRouter? input = null, Input.PenRouter? pen = null, DevicePairing? pairing = null)
    {
        _pairing = pairing;
        if (pairing != null) pairing.DeviceRevoked += OnDeviceRevoked;
        _input = input;
        _pen = pen;
        _clientScreen = clientScreen;
        _hub = hub;
        _options = options;
        _buildId = buildId;
        _loggers = loggers;
        _log = loggers.CreateLogger("WebSocket");
    }

    public async Task HandleAsync(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest)
        {
            ctx.Response.StatusCode = 400;
            return;
        }
        using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        var id = "c" + Interlocked.Increment(ref _nextId);
        var remote = $"{ctx.Connection.RemoteIpAddress?.MapToIPv4()}:{ctx.Connection.RemotePort}";
        var clientLog = _loggers.CreateLogger($"Client {id}");
        var session = new ClientSession(id, remote, new WebSocketSink(ws), _options.MaxQueueDelayMs, _options.MaxQueueBytes, _log);
        _log.LogInformation("Client {Id} connected from {Remote}", id, remote);

        using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        var conn = new Connection
        {
            Session = session, Log = clientLog, Cts = connCts,
            Address = ctx.Connection.RemoteIpAddress?.MapToIPv4().ToString() ?? "?",
            Authorized = _pairing == null || !_pairing.Required,
        };
        _connections[id] = conn;
        session.EnqueueControl(new { t = "welcome", protocol = Protocol.Version, buildId = _buildId, clientId = id, server = "ipad-display" });
        var sendTask = Task.Run(async () =>
        {
            try
            {
                await session.RunSendLoopAsync(connCts.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _log.LogInformation("Client {Id} send loop ended: {Message}", id, ex.Message);
            }
            finally
            {
                connCts.Cancel();
            }
        });

        string closeReason = "closed by client";
        try
        {
            closeReason = await ReceiveLoopAsync(ws, conn, connCts.Token);
        }
        catch (OperationCanceledException)
        {
            closeReason = ctx.RequestAborted.IsCancellationRequested ? "connection aborted" : "timeout/send failure";
        }
        catch (WebSocketException ex)
        {
            closeReason = "socket error: " + ex.Message;
        }
        catch (Exception ex)
        {
            closeReason = "error: " + ex.Message;
            _log.LogWarning(ex, "Client {Id} receive loop failed", id);
        }
        finally
        {
            _connections.TryRemove(id, out _);
            _hub.Detach(session);
            _input?.ReleaseAll(session.Id, "disconnected");
            _pen?.ReleaseAll(session.Id, "disconnected");
            connCts.Cancel();
            try { await sendTask; } catch { }
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try
                {
                    using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", closeCts.Token);
                }
                catch { ws.Abort(); }
            }
            _log.LogInformation("Client {Id} disconnected ({Reason}) after {Sec:0} s", id, closeReason, (DateTime.Now - session.ConnectedAt).TotalSeconds);
        }
    }

    private async Task<string> ReceiveLoopAsync(WebSocket ws, Connection conn, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            using var message = new MemoryStream();
            while (!ct.IsCancellationRequested)
            {
                // Liveness: the client pings every 2 s; silence for 15 s means the iPad went away (sleep, Wi-Fi).
                using var rxCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                rxCts.CancelAfter(ReceiveTimeout);
                ValueWebSocketReceiveResult r;
                try
                {
                    r = await ws.ReceiveAsync(buffer.AsMemory(), rxCts.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return $"no message for {ReceiveTimeout.TotalSeconds:0} s";
                }
                if (r.MessageType == WebSocketMessageType.Close) return "closed by client";
                message.Write(buffer, 0, r.Count);
                if (message.Length > 1024 * 1024) return "message too large";
                if (!r.EndOfMessage) continue;
                var bytes = message.ToArray();
                message.SetLength(0);
                if (r.MessageType != WebSocketMessageType.Text) continue;
                HandleControl(bytes, conn);
            }
            return "cancelled";
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void HandleControl(byte[] json, Connection conn)
    {
        var session = conn.Session;
        var clientLog = conn.Log;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { _log.LogDebug("Client {Id}: invalid JSON", session.Id); return; }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("t", out var tEl)) return;
            switch (tEl.GetString())
            {
                case "hello":
                {
                    var caps = new ClientCapabilities
                    {
                        H264 = GetBool(root, "codecs", "h264", true),
                        Hevc = GetBool(root, "codecs", "hevc", false),
                        UserAgent = root.TryGetProperty("ua", out var ua) ? ua.GetString() ?? "" : "",
                        BuildId = root.TryGetProperty("buildId", out var b) ? b.GetString() ?? "" : "",
                        Screen = root.TryGetProperty("screen", out var sc) ? sc.Clone() : null,
                    };
                    clientLog.LogInformation("hello: h264={H264} hevc={Hevc} build={Build} screen={Screen} ua={Ua}",
                        caps.H264, caps.Hevc, caps.BuildId, caps.Screen?.GetRawText() ?? "-", caps.UserAgent);
                    if (!conn.Authorized)
                    {
                        session.Caps = caps; // used once the device is approved
                        var token = root.TryGetProperty("deviceToken", out var tk) && tk.ValueKind == JsonValueKind.String ? tk.GetString() : null;
                        var known = _pairing!.Authorize(token, conn.Address);
                        if (known == null)
                        {
                            if (!conn.PairingStarted)
                            {
                                conn.PairingStarted = true;
                                _ = PairAsync(conn, token);
                            }
                            break;
                        }
                        conn.Authorized = true;
                        session.DeviceId = known.Id;
                        clientLog.LogInformation("approved device {Id} ({Name})", known.Id, known.Name);
                        session.EnqueueControl(new { t = "paired", deviceId = known.Id, name = known.Name });
                    }
                    if (!session.Attached)
                    {
                        session.Caps = caps;
                        _hub.Attach(session);
                    }
                    else
                    {
                        _hub.UpdateCapabilities(session, caps);
                    }
                    _clientScreen?.Invoke(caps.Screen);
                    break;
                }
                case "ping":
                {
                    var pid = root.TryGetProperty("id", out var idEl) ? idEl.Clone() : default;
                    session.EnqueueControl(new { t = "pong", id = pid.ValueKind == JsonValueKind.Undefined ? (object?)null : pid }, urgent: true);
                    break;
                }
                case "resync" when session.Attached:
                {
                    var reason = root.TryGetProperty("reason", out var r) ? r.GetString() ?? "" : "";
                    clientLog.LogInformation("resync requested: {Reason}", reason);
                    _hub.Resync(session, "client: " + reason, resendConfig: true);
                    break;
                }
                case "in":
                    // Mouse primitives from the iPad's gesture recogniser (P2). Only attached clients may inject.
                    if (session.Attached) _input?.Handle(session.Id, root);
                    break;
                case "pen":
                    // Apple Pencil samples (P3).
                    if (session.Attached) _pen?.Handle(session.Id, root);
                    break;
                case "screen":
                {
                    if (!session.Attached)
                    {
                        // Not approved yet: remember it for when the stream starts, but do not touch the displays.
                        session.Caps.Screen = root.TryGetProperty("screen", out var early) ? early.Clone() : null;
                        break;
                    }
                    // iPad rotated or the viewport changed: may switch the virtual display's resolution.
                    var screen = root.TryGetProperty("screen", out var sc) ? sc.Clone() : (JsonElement?)null;
                    clientLog.LogInformation("screen changed: {Screen}", screen?.GetRawText() ?? "-");
                    session.Caps.Screen = screen;
                    _clientScreen?.Invoke(screen);
                    break;
                }
                case "stats":
                    session.LastClientStats = root.Clone();
                    session.LastClientStatsAt = DateTime.Now;
                    if (DateTime.Now - conn.LastStatsLog > TimeSpan.FromSeconds(60))
                    {
                        conn.LastStatsLog = DateTime.Now;
                        clientLog.LogInformation("stats {Json}", root.GetRawText());
                    }
                    break;
                case "log":
                {
                    var level = root.TryGetProperty("level", out var l) ? l.GetString() : "info";
                    var msg = root.TryGetProperty("msg", out var m) ? m.GetString() ?? "" : "";
                    if (msg.Length > 4000) msg = msg[..4000] + "…";
                    var lvl = level switch { "error" => LogLevel.Error, "warn" => LogLevel.Warning, "debug" => LogLevel.Debug, _ => LogLevel.Information };
                    clientLog.Log(lvl, "{Msg}", msg);
                    break;
                }
            }
        }
    }

    /// <summary>Unknown iPad: ask the user on the PC and attach the stream once it is allowed.</summary>
    private async Task PairAsync(Connection conn, string? token)
    {
        var session = conn.Session;
        var req = _pairing!.Begin(token, conn.Address, out var refusal);
        if (req == null)
        {
            session.EnqueueControl(new { t = "pair-denied", reason = refusal == PairingOutcome.Busy ? "busy" : "denied" });
            CloseSoon(conn);
            return;
        }
        PairingOutcome outcome;
        try
        {
            session.EnqueueControl(new { t = "pair", code = req.DisplayCode, deviceId = req.DeviceId, expiresInSec = (int)(req.ExpiresAt - DateTime.Now).TotalSeconds });
            outcome = await _pairing.WaitAsync(req, conn.Cts.Token);
        }
        finally
        {
            _pairing.Leave(req);
        }
        conn.Log.LogInformation("pairing {Outcome}", outcome);
        if (outcome == PairingOutcome.Cancelled) return; // connection gone
        if (outcome != PairingOutcome.Approved)
        {
            session.EnqueueControl(new { t = "pair-denied", reason = outcome == PairingOutcome.TimedOut ? "timeout" : "denied" });
            CloseSoon(conn);
            return;
        }
        conn.Authorized = true;
        session.DeviceId = req.DeviceId;
        session.EnqueueControl(new { t = "paired", deviceId = req.DeviceId, name = req.Name });
        if (!session.Attached) _hub.Attach(session);
        _clientScreen?.Invoke(session.Caps.Screen);
    }

    /// <summary>Lets the last control message reach the client, then ends the connection.</summary>
    private static void CloseSoon(Connection conn) =>
        _ = Task.Delay(1000).ContinueWith(_ => { try { conn.Cts.Cancel(); } catch (ObjectDisposedException) { } });

    private void OnDeviceRevoked(string deviceId)
    {
        foreach (var c in _connections.Values.Where(c => c.Session.DeviceId == deviceId))
        {
            c.Log.LogInformation("device {Id} revoked: disconnecting", deviceId);
            c.Session.EnqueueControl(new { t = "pair-denied", reason = "revoked" });
            CloseSoon(c);
        }
    }

    private static bool GetBool(JsonElement root, string obj, string prop, bool def)
    {
        if (root.TryGetProperty(obj, out var o) && o.ValueKind == JsonValueKind.Object && o.TryGetProperty(prop, out var v))
            return v.ValueKind == JsonValueKind.True;
        return def;
    }
}
