using System.Diagnostics;
using IpadDisplay.Core.Media;
using Microsoft.Extensions.Logging;

namespace IpadDisplay.Core.Streaming;

/// <summary>
/// Fan-out point between the capture pipeline and all connected clients. Keeps the current decoder config and
/// a cache of the current GOP so late joiners and resyncing clients get a picture immediately — important
/// because with dup_frames=0 a static desktop may not produce a new keyframe for a long time.
/// Lock order: hub lock, then session lock (sessions never call into the hub while holding their own lock).
/// </summary>
public sealed class StreamHub
{
    private const int MaxGopFrames = 1200;
    private const long MaxGopBytes = 64L * 1024 * 1024;

    private readonly ILogger _log;
    private readonly object _lock = new();
    private readonly List<ClientSession> _clients = new();
    private readonly List<FrameMessage> _gop = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Queue<(long Ticks, int Bytes)> _recent = new();
    private long _gopBytes;
    private bool _gopValid;
    private uint _generation;
    private VideoConfig? _config;
    private byte[]? _configJson;
    private string _encoderId = "";

    public StreamHub(ILogger log) => _log = log;

    /// <summary>Raised (outside the lock) when the number of attached clients changes.</summary>
    public event Action? ClientsChanged;

    /// <summary>Raised (outside the lock) when the running stream cannot be decoded by an attached client.</summary>
    public event Action<string>? CodecRenegotiationNeeded;

    public long FramesIn { get; private set; }
    public long KeyframesIn { get; private set; }
    public long BytesIn { get; private set; }
    public DateTime? LastFrameAt { get; private set; }
    public uint Generation { get { lock (_lock) return _generation; } }
    public VideoConfig? Config { get { lock (_lock) return _config; } }
    public string EncoderId { get { lock (_lock) return _encoderId; } }

    public int ClientCount { get { lock (_lock) return _clients.Count; } }

    public IReadOnlyList<ClientSession> Clients { get { lock (_lock) return _clients.ToList(); } }

    /// <summary>Codec every attached client can decode; HEVC only if all of them can.</summary>
    public bool AllClientsSupport(VideoCodec codec)
    {
        lock (_lock) return _clients.Count > 0 && _clients.All(c => c.Caps.Supports(codec));
    }

    public double MonotonicMicros => _clock.Elapsed.TotalMilliseconds * 1000.0;

    public void PublishConfig(VideoConfig config, string encoderId)
    {
        lock (_lock)
        {
            _generation++;
            _config = config;
            _encoderId = encoderId;
            _configJson = Protocol.JsonBytes(new
            {
                t = "config",
                gen = _generation,
                codec = config.CodecString,
                description = Convert.ToBase64String(config.Description),
                encoder = encoderId,
            });
            _gop.Clear();
            _gopBytes = 0;
            _gopValid = false;
            foreach (var c in _clients)
            {
                if (c.Caps.Supports(config.Codec)) c.BeginGeneration(_generation, _configJson);
            }
        }
        _log.LogInformation("Stream generation {Gen}: {Codec} via {Encoder}", _generation, config.CodecString, encoderId);
    }

    public void PublishFrame(bool key, ReadOnlySpan<byte> payload)
    {
        lock (_lock)
        {
            if (_config == null) return;
            var msg = new FrameMessage(_generation, key, Protocol.BuildVideoMessage(_generation, key, MonotonicMicros, payload), Stopwatch.GetTimestamp());
            FramesIn++;
            BytesIn += payload.Length;
            LastFrameAt = DateTime.Now;
            if (key) KeyframesIn++;
            var now = Stopwatch.GetTimestamp();
            _recent.Enqueue((now, payload.Length));
            while (_recent.Count > 0 && Stopwatch.GetElapsedTime(_recent.Peek().Ticks).TotalSeconds > 2) _recent.Dequeue();

            if (key)
            {
                _gop.Clear();
                _gopBytes = 0;
                _gopValid = true;
            }
            if (_gopValid)
            {
                if (_gop.Count < MaxGopFrames && _gopBytes + msg.Buffer.Length < MaxGopBytes)
                {
                    _gop.Add(msg);
                    _gopBytes += msg.Buffer.Length;
                }
                else
                {
                    // Too long to replay; late joiners wait for the next keyframe instead.
                    _gop.Clear();
                    _gopBytes = 0;
                    _gopValid = false;
                }
            }
            foreach (var c in _clients) c.OfferFrame(msg);
        }
    }

    /// <summary>Frames/s and bits/s over the last two seconds.</summary>
    public (double Fps, double Bps) Rates()
    {
        lock (_lock)
        {
            while (_recent.Count > 0 && Stopwatch.GetElapsedTime(_recent.Peek().Ticks).TotalSeconds > 2) _recent.Dequeue();
            long bytes = 0;
            foreach (var r in _recent) bytes += r.Bytes;
            return (_recent.Count / 2.0, bytes * 8 / 2.0);
        }
    }

    public void Attach(ClientSession session)
    {
        string? mismatch = null;
        session.ResyncNeeded = (s, reason) => Resync(s, reason, resendConfig: false);
        lock (_lock)
        {
            if (_clients.Contains(session)) return; // approval and a repeated hello can race
            _clients.Add(session);
            session.Attached = true;
            mismatch = StartClientLocked(session);
        }
        _log.LogInformation("Client {Id} ({Remote}) attached; {Count} client(s). h264={H264} hevc={Hevc}",
            session.Id, session.Remote, ClientCount, session.Caps.H264, session.Caps.Hevc);
        ClientsChanged?.Invoke();
        if (mismatch != null) CodecRenegotiationNeeded?.Invoke(mismatch);
    }

    /// <summary>Client sent a new hello (e.g. HEVC decoding failed and it now only offers H.264).</summary>
    public void UpdateCapabilities(ClientSession session, ClientCapabilities caps)
    {
        string? mismatch = null;
        lock (_lock)
        {
            session.Caps = caps;
            if (!session.Attached) return;
            mismatch = StartClientLocked(session);
        }
        if (mismatch != null) CodecRenegotiationNeeded?.Invoke(mismatch);
    }

    private string? StartClientLocked(ClientSession session)
    {
        if (_config == null || _configJson == null) return null; // pipeline not running yet; config follows
        if (!session.Caps.Supports(_config.Codec))
        {
            session.MarkWaitingForKey();
            return $"client {session.Id} cannot decode {_config.Codec}";
        }
        session.BeginGeneration(_generation, _configJson);
        if (_gopValid && _gop.Count > 0) session.ReplaceVideo(_gop);
        return null;
    }

    public void Detach(ClientSession session)
    {
        bool removed;
        lock (_lock)
        {
            removed = _clients.Remove(session);
            session.Attached = false;
        }
        if (!removed) return;
        _log.LogInformation("Client {Id} detached; {Count} client(s) left. sent={Sent} dropped={Dropped} congestion={Cong} resyncs={Resyncs}",
            session.Id, ClientCount, session.FramesSent, session.FramesDropped, session.CongestionEvents, session.Resyncs);
        ClientsChanged?.Invoke();
    }

    /// <summary>
    /// Bring a client to the current picture: optionally resend the config (after a decoder error the client
    /// rebuilt its decoder), then replay the cached GOP.
    /// </summary>
    public void Resync(ClientSession session, string reason, bool resendConfig)
    {
        lock (_lock)
        {
            if (!session.Attached || _config == null || _configJson == null || !session.Caps.Supports(_config.Codec)) return;
            if (resendConfig) session.BeginGeneration(_generation, _configJson);
            if (_gopValid && _gop.Count > 0) session.ReplaceVideo(_gop);
            else if (resendConfig) session.MarkWaitingForKey();
        }
        _log.LogDebug("Resync client {Id}: {Reason}", session.Id, reason);
    }

    /// <summary>
    /// The pipeline stopped. Clients keep showing their last picture; the next generation's config replaces it.
    /// </summary>
    public void StreamStopped()
    {
        lock (_lock)
        {
            _config = null;
            _configJson = null;
            _gop.Clear();
            _gopBytes = 0;
            _gopValid = false;
        }
    }
}
