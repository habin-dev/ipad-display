using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace IpadDisplay.Core.Streaming;

/// <summary>
/// One connected browser. Owns an outgoing queue drained by a single send loop.
///
/// Congestion control: when unsent video piles up (too old or too many bytes) all queued video is discarded and
/// delta frames are dropped until the next keyframe, so latency recovers instead of growing. If no keyframe
/// arrives soon (static desktop + dup_frames=0 means keyframes can be far apart), the hub replays the cached
/// GOP (last keyframe + following deltas), which brings the client to the current picture immediately.
/// </summary>
public sealed class ClientSession
{
    public static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(10);
    internal const int ResyncAfterMs = 700;

    private readonly IMessageSink _sink;
    private readonly ILogger _log;
    private readonly int _maxDelayMs;
    private readonly long _maxBytes;
    private readonly object _lock = new();
    private readonly LinkedList<OutMsg> _queue = new();
    private readonly SemaphoreSlim _signal = new(0);
    private long _queuedVideoBytes;
    private bool _waitingForKey;
    private long _waitingSince;
    private bool _resyncRequested;

    public ClientSession(string id, string remote, IMessageSink sink, int maxDelayMs, long maxBytes, ILogger log)
    {
        Id = id;
        Remote = remote;
        _sink = sink;
        _maxDelayMs = maxDelayMs;
        _maxBytes = maxBytes;
        _log = log;
        ConnectedAt = DateTime.Now;
    }

    public string Id { get; }
    public string Remote { get; }
    public DateTime ConnectedAt { get; }
    /// <summary>Approved device this connection belongs to (null until approved, or when approval is off).</summary>
    public string? DeviceId { get; set; }
    public ClientCapabilities Caps { get; set; } = new();

    /// <summary>Generation this client is currently receiving; frames of other generations are not offered.</summary>
    internal uint ActiveGeneration { get; private set; }
    internal bool Attached { get; set; }

    /// <summary>Called by the send loop (outside any lock) when the client needs a GOP replay.</summary>
    internal Action<ClientSession, string>? ResyncNeeded { get; set; }

    // Stats
    public long FramesSent;
    public long FramesDropped;
    public long BytesSent;
    public long CongestionEvents;
    public long Resyncs;
    public JsonElement? LastClientStats { get; set; }
    public DateTime LastClientStatsAt { get; set; }
    public bool WaitingForKey { get { lock (_lock) return _waitingForKey; } }

    public int QueuedMessages { get { lock (_lock) return _queue.Count; } }
    public long QueuedVideoBytes { get { lock (_lock) return _queuedVideoBytes; } }

    private readonly record struct OutMsg(byte[] Data, bool Text, bool Video, long Ticks);

    public void EnqueueControl(object message, bool urgent = false)
    {
        var bytes = Protocol.JsonBytes(message);
        lock (_lock)
        {
            var m = new OutMsg(bytes, true, false, Stopwatch.GetTimestamp());
            if (urgent) _queue.AddFirst(m); else _queue.AddLast(m);
        }
        _signal.Release();
    }

    /// <summary>Start of a new stream generation (pipeline (re)started): drop old video, send config, expect a keyframe.</summary>
    internal void BeginGeneration(uint generation, byte[] configJson)
    {
        lock (_lock)
        {
            PurgeVideoLocked(countAsDropped: false);
            _queue.AddLast(new OutMsg(configJson, true, false, Stopwatch.GetTimestamp()));
            ActiveGeneration = generation;
            _waitingForKey = true;
            _waitingSince = Stopwatch.GetTimestamp();
            _resyncRequested = false;
        }
        _signal.Release();
    }

    /// <summary>Replace whatever video is queued with a GOP snapshot that starts with a keyframe.</summary>
    internal void ReplaceVideo(IReadOnlyList<FrameMessage> gop)
    {
        lock (_lock)
        {
            PurgeVideoLocked(countAsDropped: true);
            foreach (var f in gop)
            {
                _queue.AddLast(new OutMsg(f.Buffer, false, true, f.CreatedTicks));
                _queuedVideoBytes += f.Buffer.Length;
            }
            _waitingForKey = gop.Count == 0;
            if (_waitingForKey) _waitingSince = Stopwatch.GetTimestamp();
            _resyncRequested = false;
            Resyncs++;
        }
        _signal.Release();
    }

    internal void MarkWaitingForKey()
    {
        lock (_lock)
        {
            PurgeVideoLocked(countAsDropped: true);
            if (!_waitingForKey) _waitingSince = Stopwatch.GetTimestamp();
            _waitingForKey = true;
            _resyncRequested = false;
        }
    }

    /// <summary>Called by the hub for every new frame of the active generation.</summary>
    internal void OfferFrame(FrameMessage f)
    {
        lock (_lock)
        {
            if (f.Generation != ActiveGeneration) return;
            if (_waitingForKey)
            {
                if (!f.IsKey)
                {
                    FramesDropped++;
                    return;
                }
                _waitingForKey = false;
            }
            else if (IsCongestedLocked(f.Buffer.Length))
            {
                CongestionEvents++;
                var age = QueueAgeMsLocked();
                var kb = _queuedVideoBytes / 1024;
                var dropped = PurgeVideoLocked(countAsDropped: true);
                _log.LogInformation("Client {Id}: congestion (queue {Age} ms / {Kb} KB), dropped {Dropped} queued frames, {Next}",
                    Id, age, kb, dropped, f.IsKey ? "resuming at this keyframe" : "waiting for next keyframe");
                if (!f.IsKey)
                {
                    FramesDropped++;
                    _waitingForKey = true;
                    _waitingSince = Stopwatch.GetTimestamp();
                    _resyncRequested = false;
                    return;
                }
            }
            _queue.AddLast(new OutMsg(f.Buffer, false, true, f.CreatedTicks));
            _queuedVideoBytes += f.Buffer.Length;
        }
        _signal.Release();
    }

    private bool IsCongestedLocked(int incoming)
    {
        if (_queuedVideoBytes == 0) return false;
        if (_queuedVideoBytes + incoming > _maxBytes) return true;
        return QueueAgeMsLocked() > _maxDelayMs;
    }

    private long QueueAgeMsLocked()
    {
        foreach (var m in _queue)
        {
            if (m.Video) return (long)Stopwatch.GetElapsedTime(m.Ticks).TotalMilliseconds;
        }
        return 0;
    }

    private int PurgeVideoLocked(bool countAsDropped)
    {
        int n = 0;
        var node = _queue.First;
        while (node != null)
        {
            var next = node.Next;
            if (node.Value.Video)
            {
                _queue.Remove(node);
                n++;
            }
            node = next;
        }
        _queuedVideoBytes = 0;
        if (countAsDropped) FramesDropped += n;
        return n;
    }

    private bool TryDequeue(out OutMsg msg)
    {
        lock (_lock)
        {
            var first = _queue.First;
            if (first == null)
            {
                msg = default;
                return false;
            }
            _queue.RemoveFirst();
            msg = first.Value;
            if (msg.Video) _queuedVideoBytes -= msg.Data.Length;
            return true;
        }
    }

    /// <summary>True when the client has been waiting for a keyframe for a while with nothing queued.</summary>
    private bool NeedsResync()
    {
        lock (_lock)
        {
            if (!_waitingForKey || _resyncRequested || _queuedVideoBytes > 0) return false;
            if (Stopwatch.GetElapsedTime(_waitingSince).TotalMilliseconds < ResyncAfterMs) return false;
            _resyncRequested = true;
            return true;
        }
    }

    public async Task RunSendLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await _signal.WaitAsync(250, ct).ConfigureAwait(false);
            if (NeedsResync()) ResyncNeeded?.Invoke(this, "no keyframe after drop");
            while (TryDequeue(out var msg))
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(SendTimeout);
                try
                {
                    await _sink.SendAsync(msg.Data, msg.Text, timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException($"Send to client {Id} blocked for {SendTimeout.TotalSeconds:0} s; dropping connection.");
                }
                BytesSent += msg.Data.Length;
                if (msg.Video) FramesSent++;
            }
        }
    }
}
